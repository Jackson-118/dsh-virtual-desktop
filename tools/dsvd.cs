// dsvd.cs — DSH 虚拟桌面宿主（正式版）
//   · 从凭据管理器取回一次性保存的开机密码，做 NLA 预认证（ClearTextPassword）
//   · ConnectToChildSession 连本机真子会话（同一块磁盘、同一套软件与原位图标）
//   · 按设置文件里的分辨率/画质/优先级启动，窗口可缩放
//   · 状态写 %TEMP%\vd\status.json，供 DSH 设置面板读取
//
// 用法:
//   dsvd.exe                按设置启动
//   dsvd.exe --w 1600 --h 900
//   dsvd.exe --hidden       预连接但不显示（1% 不透明度留在原位，避免 RDP 控件因 SW_HIDE 断连）
//   dsvd.exe --probe        只打印凭据/设置，不连
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMsRdpExtendedSettings
{
    void put_Property([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    [return: MarshalAs(UnmanagedType.Struct)]
    object get_Property([MarshalAs(UnmanagedType.BStr)] string name);
}

/// <summary>
/// f72：本进程在 Main 里调用过 UIAutomation（f69 ResolveHostAumidFromTaskbar）后，
/// Windows 会把进程提升为 SYSTEM_DPI_AWARE。此时 150% 屏幕上：
///   · GDI DESKTOPHORZRES 与 HORZRES 都是 2560 → 物理/逻辑比值恒为 1.0（f66 的 GDI 方案失效）；
///   · Screen.PrimaryScreen.Bounds 也直接是物理 2560×1600；
///   · 只有 GetDpiForSystem（SysAWARE 进程返回真实系统 DPI 144，已实测）或
///     PMv2 线程上的 GetDpiForSystem/GetDpiForMonitor 才是可靠缩放比。
/// f71 因为 GDI 早退 1.0，把 150% 机器误判成 100%，子会话按 100% 排版，图标比主桌面小一圈。
/// 现在多源探测取最大值：PMv2 探测线程 > 当前进程 GetDpiForSystem > GDI 物理/逻辑比值 > 注册表；
/// 物理 = 逻辑 × Scale，100% 时 Scale=1。
/// </summary>
static class DpiFix
{
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
    const int HORZRES = 8;          // 逻辑桌面宽度（DPI-unaware 进程被虚拟化后的值）
    const int VERTRES = 10;         // 逻辑桌面高度
    const int DESKTOPHORZRES = 118; // 物理桌面宽度（不受 DPI 虚拟化影响）
    const int DESKTOPVERTRES = 117; // 物理桌面高度
    static bool probed;
    static double scale = 1.0;
    static string source = "default-96";
    static int physW = 0, physH = 0;
    public static double Scale
    {
        get
        {
            Ensure();
            return scale;
        }
    }
    public static string Source { get { Ensure(); return source; } }
    /// <summary>f71：宿主主屏物理像素尺寸（DESKTOPHORZRES/DESKTOPVERTRES，不受 DPI 虚拟化影响）。
    /// 子会话桌面必须用这个尺寸 + 相同缩放百分比，Explorer 图标网格才会与主屏一一对应。</summary>
    public static int PhysicalWidth
    {
        get
        {
            Ensure();
            if (physW > 0) return physW;
            try { return (int)Math.Round(Screen.PrimaryScreen.Bounds.Width * Scale); } catch { return 0; }
        }
    }
    public static int PhysicalHeight
    {
        get
        {
            Ensure();
            if (physH > 0) return physH;
            try { return (int)Math.Round(Screen.PrimaryScreen.Bounds.Height * Scale); } catch { return 0; }
        }
    }
    /// <summary>f72：在一条临时 PMv2（PerMonitorV2）线程上问系统真实 DPI。
    /// 不受调用进程被 UIAutomation 提升为 SYSTEM_DPI_AWARE 的影响：
    /// 在 150% 子会话里实测 PMv2 线程 GetDpiForSystem/GetDpiForMonitor 均返回 144。</summary>
    static uint ProbeThreadSystemDpi()
    {
        uint found = 0;
        try
        {
            var th = new Thread(() =>
            {
                try
                {
                    IntPtr prev = SetThreadDpiAwarenessContext(new IntPtr(-4));
                    try
                    {
                        uint d = GetDpiForSystem();
                        if (d >= 48 && d <= 960) found = d;
                        if (found == 0 || found == 96)
                        {
                            try
                            {
                                IntPtr mon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, 1);
                                uint dx, dy;
                                if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx >= 48 && dx <= 960) found = dx;
                            }
                            catch { }
                        }
                    }
                    finally { try { SetThreadDpiAwarenessContext(prev); } catch { } }
                }
                catch { }
            });
            th.IsBackground = true;
            th.Start();
            th.Join(800);
        }
        catch { }
        return found;
    }
    static void Ensure()
    {
        if (probed) return;
        probed = true;
        // f72：多源探测，取最大可信值。历史教训：
        //  · f65 进程 unaware：GetDpiForSystem=96 不可用，GDI phys/logical=2560/1707≈1.5 可用；
        //  · f69 加入 UIA 找任务栏 AUMID 后进程变 SYSTEM_DPI_AWARE：GDI 变成 2560/2560=1.0，
        //    f71 被这个 1.0 早退骗过，150% 机器全按 100% 同步给子会话（图标小一圈的根因）。
        int gdiPhysW = 0, gdiPhysH = 0, gdiLogW = 0;
        try
        {
            IntPtr hdc = GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try
                {
                    gdiPhysW = GetDeviceCaps(hdc, DESKTOPHORZRES);
                    gdiPhysH = GetDeviceCaps(hdc, DESKTOPVERTRES);
                    gdiLogW = GetDeviceCaps(hdc, HORZRES);
                }
                finally { ReleaseDC(IntPtr.Zero, hdc); }
            }
        }
        catch { }
        if (gdiPhysW > 0) { physW = gdiPhysW; physH = gdiPhysH > 0 ? gdiPhysH : 0; }

        double best = 0;
        string bestSrc = "";
        // 1) PMv2 临时线程：任何进程 DPI 感知状态下都能返回真实系统 DPI
        try
        {
            uint td = ProbeThreadSystemDpi();
            if (td >= 48 && td <= 960 && td != 96)
            {
                best = td / 96.0;
                bestSrc = "pmv2:" + td;
            }
            else if (td == 96) { best = 1.0; bestSrc = "pmv2:96"; }
        }
        catch { }
        // 2) 当前进程 GetDpiForSystem（系统 DPI 感知进程在 150% 下实测返回 144）
        try
        {
            uint cd = GetDpiForSystem();
            if (cd >= 48 && cd <= 960)
            {
                double s = cd / 96.0;
                if (s > best + 0.004) { best = s; bestSrc = "GetDpiForSystem:" + cd; }
            }
        }
        catch { }
        // 3) GDI 物理/逻辑（仅当进程 unaware 且比值明显 >1 时可信；system-aware 时恒为 1.0）
        if (gdiPhysW > 0 && gdiLogW > 0)
        {
            double s = gdiPhysW / (double)gdiLogW;
            if (s >= 1.05 && s <= 4.0 && s > best + 0.004)
            {
                best = Math.Round(s, 4);
                bestSrc = "gdi:phys/logical(" + gdiPhysW + "/" + gdiLogW + ")";
            }
        }
        if (best >= 0.99 && best <= 4.0)
        {
            scale = Math.Round(best, 4);
            source = bestSrc;
            return;
        }
        // 4) 旧系统兜底：HKCU\Control Panel\Desktop\LogPixels（125%=120, 150%=144...）
        try
        {
            object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "LogPixels", null);
            if (v != null)
            {
                int lp = Convert.ToInt32(v);
                if (lp >= 48 && lp <= 960 && lp != 96) { scale = lp / 96.0; source = "registry:" + lp; return; }
            }
        }
        catch { }
        scale = 1.0; source = "fallback-96";
    }
    public static bool IsScaled { get { return Scale > 1.001; } }
    /// <summary>f65：由 VisibleFrame 自校准反推出更可信的缩放比时，覆盖全局值供底图抓屏使用。</summary>
    public static void Override(double s, string why)
    {
        if (s >= 1.0 && s <= 4.0) { probed = true; scale = s; source = why; }
    }
    public static Rectangle ToLogical(Rectangle r)
    {
        double s = Scale;
        if (s == 1.0) return r;
        return new Rectangle((int)Math.Round(r.X / s), (int)Math.Round(r.Y / s),
            (int)Math.Round(r.Width / s), (int)Math.Round(r.Height / s));
    }
    public static Rectangle ToPhysical(Rectangle r)
    {
        double s = Scale;
        if (s == 1.0) return r;
        return new Rectangle((int)Math.Round(r.X * s), (int)Math.Round(r.Y * s),
            (int)Math.Round(r.Width * s), (int)Math.Round(r.Height * s));
    }
}

class AxRdp : AxHost
{
    // f52/B 诊断：记录鼠标左键事件 + 容器是否收到鼠标心跳，判读「双击打不开应用」卡在哪一层。
    // 真机看 %TEMP%\vd\dsvd.log 里以 "B diag:" 开头的行。纯日志，不改任何输入链路。
    [DllImport("user32.dll")] static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
    const int SM_CXDOUBLECLK = 36, SM_CYDOUBLECLK = 37;
    static bool seenMouse = false;
    int lastDownTick = 0;
    int lastDownX = 0;
    int lastDownY = 0;
    public AxRdp(string clsid) : base(clsid) { }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0201) { try { P.FocusRdpFromMouse(); } catch { } } // WM_LBUTTONDOWN
        // B2：一次性心跳 —— 确认 AxRdp 容器到底收不收得到鼠标消息（0x0200~0x0209）。
        // 收得到 → 问题在「合成双击」或 RDP 转发；收不到 → 鼠标落在 RDP 内部子窗口，容器看不到。
        if (!seenMouse && m.Msg >= 0x0200 && m.Msg <= 0x0209)
        {
            seenMouse = true;
            try { P.DiagLog("container first mouse msg 0x" + m.Msg.ToString("X")); } catch { }
        }
        // 0x0201=WM_LBUTTONDOWN 0x0202=WM_LBUTTONUP 0x0203=WM_LBUTTONDBLCLK
        if (m.Msg == 0x0201 || m.Msg == 0x0202 || m.Msg == 0x0203)
        {
            try
            {
                int x = (short)((long)m.LParam & 0xFFFF);
                int y = (short)(((long)m.LParam >> 16) & 0xFFFF);
                int now = Environment.TickCount;
                if (m.Msg == 0x0201)
                {
                    // 用系统真实双击时间/双击矩形判定，而不是硬编码 700ms，避免漏报/误报。
                    int dblTime = (int)GetDoubleClickTime();
                    if (dblTime <= 0) dblTime = 500;
                    int cx = GetSystemMetrics(SM_CXDOUBLECLK); if (cx <= 0) cx = 4;
                    int cy = GetSystemMetrics(SM_CYDOUBLECLK); if (cy <= 0) cy = 4;
                    int dt = now - lastDownTick;
                    bool timeOk = lastDownTick != 0 && dt >= 0 && dt <= dblTime;
                    bool posOk = Math.Abs(x - lastDownX) <= cx && Math.Abs(y - lastDownY) <= cy;
                    if (timeOk && posOk)
                        P.DiagLog("2nd LBTNDOWN dt=" + dt + "ms/" + dblTime + " pos(" + x + "," + y + ")~(" + lastDownX + "," + lastDownY + ") within dblclk rect, no-0x0203 yet");
                    lastDownTick = now; lastDownX = x; lastDownY = y;
                }
                else if (m.Msg == 0x0203)
                {
                    P.DiagLog("LBTNDBLCLK 0x0203 @(" + x + "," + y + ")");
                }
            }
            catch { }
        }
        base.WndProc(ref m);
    }
}

static class P
{
    static string Dir = Path.Combine(Path.GetTempPath(), "vd");
    static string SettingsPath = Path.Combine(Dir, "settings.json");
    static string StatusPath = Path.Combine(Dir, "status.json");
    static string LogPath = Path.Combine(Dir, "dsvd.log");
    // 任务栏那个小圆点写这个标记：存在 = 要「隐藏」窗口（进程和子会话都留着）
    static string HideFlag = Path.Combine(Dir, "hidden.flag");
    static string SuspendFlag = Path.Combine(Dir, "suspended.flag");
    // f41/功能B（页面归属）：前端探测到用户不在对话页（插件市场 / 插件 / 自动化任务
    // 等页面）时写这个标记。存在 = 小屏应该 park 到屏外，和 SuspendFlag 走同一条
    // 隐藏路径（两源叠加：任一源仍存在就继续保持隐藏）。
    static string PageFlag = Path.Combine(Dir, "page-away.flag");
    // f41/功能A（占用锁）：插件服务端 index.js 写的 owner.json（{conv,since,at}）。
    // 宿主**不参与占用判定**——权威在服务端；这里只把它抄进 status.json，方便
    // 直接读状态文件的前端/工具判读（前端主路径走 /status 接口，不读这个文件）。
    static string OwnerPath = Path.Combine(Dir, "owner.json");
    // f41/功能C（T04）：自动化命令文件队列。插件侧 vd_* 工具写 vd-cmd.json，
    // Poll() 每 200ms 消费一次 → 坐标归一化 → 批量写 dsvd_input 管道（guestkey
    // 在子会话里 SendInput）→ 回执写 vd-result.json（工具侧按 seq 匹配）。
    static string CmdPath = Path.Combine(Dir, "vd-cmd.json");
    static string ResultPath = Path.Combine(Dir, "vd-result.json");
    static string CapPath = Path.Combine(Dir, "vd-cap.jpg");
    // guestkey.exe 的部署目标 + 版本戳。宿主启动时把「同目录的 guestkey.exe」
    // 覆盖过去，子会话登录时由 Startup 快捷键启动它（更新需子会话重新登录才生效）。
    static string DeployDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "dsh-virtual-desktop");
    static string DeployedGuestKey = Path.Combine(DeployDir, "guestkey.exe");
    static string GuestKeyVersionFile = Path.Combine(DeployDir, "guestkey.version");
    // 必须与 tools/guestkey.cs 的 BuildTag 一字不差（guestkey.log 启动行可 grep 到）。
    // f59/问题C：新增 EDGE 命令，tag 升到 f59-edge；子会话需重登一次才会加载新 guestkey。
    // f60/点图标：新增 FIXEDGE 命令（修正 Edge .lnk 参数），tag 升到 f60-edge。
    // f61/公共桌面兜底：guestkey 新增 WMI 事件型 Edge 启动守卫（Public .lnk 因 ACL
    // 写不动）；f61 真机日志证实该订阅需管理员、无提权必失败（代码保留，降级正确）。
    // f62/残留兜底：FIXEDGE 对 patch 被拒的 .lnk 加删除兜底（仅当用户桌面存在同名
    // 已含 --user-data-dir= 的副本才删），tag 升到 f62-edge；EDGEGUARD 与 FIXEDGE
    // 入队逻辑均不改。
    // f63/图标重建兜底：FIXEDGE 扫描结束后若用户桌面完全没有 Edge .lnk，从
    // Start Menu\Programs 的母本自动重建一份到用户桌面（母本没参数则对副本补
    // EdgeVD 参数），tag 升到 f63-edge；管道命令清单与 FIXEDGE 入队时机均不改。
    // f64/开始菜单固定图标兜底：guestkey 新增非管理员可用的轮询守卫（EDGEGUARD-POLL），
    // 拦截子会话内所有「默认 profile 的 Edge 浏览器主进程」并改用 EdgeVD 重启；
    // 修复从 Win11 开始菜单固定项点 Edge 静默打不开；tag 升到 f64-edge。
    const string GuestKeyBuildTag = "f79-anim";
    // seq 幂等：<= lastCmdSeq 的命令直接忽略，绝不重复注入（重放一次点击 = 用户可见的错）。
    static long lastCmdSeq = 0;
    // f41/功能C：分轮投递状态。Poll() 跑在 UI 线程（WinForms Timer 200ms 的消息泵上），
    // 一轮只允许「一次管道连接、<=300ms」，否则 RDP 重绘/拖动/SyncSuspend 全被卡住。
    // 所以多击（MC×n）拆成多批，一轮发一批 —— 200ms 的轮询周期顺带成了双击间隔，
    // 全程不在 UI 线程 Sleep。pendingSeq != 0 表示有一条命令正在分轮投递。
    static long pendingSeq = 0;
    static string pendingOp = "";
    static System.Collections.Generic.List<string[]> pendingBatches = new System.Collections.Generic.List<string[]>();
    static int pendingIndex = 0;
    static int pendingLines = 0;      // 这条命令的「有效命令行数」（不含首行 PING 探活）
    static int pendingAttempt = 0;
    static string pendingErr = "";
    // 设置卡片的屏幕矩形；小屏窗口会把这块从 Region 里挖掉，让设置显示在前面。
    static string PanelPath = Path.Combine(Dir, "settings-panel.json");
    static Rectangle LastCut; static string LastCutKey = "";
    static Rectangle lastLoggedCut;
    static Rectangle SettingsCut;
    static bool Visible = true;
    static Mutex singleInstance;
    static bool StartHidden;
    static bool PreparedHidden; // --hidden：窗口保持 Show 状态但挪到屏幕外/透明，避免 RDP 控件因 SW_HIDE 断连
    static bool suspended;

    static string User, Pwd;
    static int W = 0, H = 0;                    // 0 = 跟随屏幕工作区，不再硬写 1920×1080
    static string Quality = "high", Priority = "aboveNormal";
    static bool SmartSize = true;
    static string WindowMode = "window";        // window = 普通窗口；full = 铺满工作区

    static Form form;
    static AxRdp ax;
    static TitleDblHook titleHook;
    static IntPtr keyHook;
    static LowLevelKeyboardProc keyProc;
    static bool winDown, altDown;
    // f28 fix 1: Ctrl/Shift were completely outside the latch state machine. A
    // global hotkey (WeChat Ctrl+Shift+S) can steal foreground between the downs
    // and the ups, so the ups never reach the RDP control and the child keeps a
    // modifier held. We only LATCH these (never swallow) so a focus loss can
    // synthesize matching key-ups locally; global hotkeys stay fully working.
    static bool ctrlDown, shiftDown;
    // f28 fix 1: set only when a Ctrl/Shift down arrived while the big-window
    // input grab was active, so a global hook never releases keys the user is
    // legitimately holding in some other application.
    static bool modsGrabbedByBig;
    static volatile bool guestAlive;
    static Rectangle SuspendRect;
    static readonly System.Collections.Concurrent.BlockingCollection<string> keyQueue = new System.Collections.Concurrent.BlockingCollection<string>();
    static bool cornerFallback;
    static Rectangle BigRect; static bool bigRectUser; static bool bootReady;
    static Icon appIcon;
    static bool ownerAutoHidden;
    // handoff §5.4: the big window also follows the DSH owner, but must NOT be
    // SW_HIDE'd (RDP ActiveX disconnects after ~15s in a truly hidden host).
    // We park it off-screen at 1% opacity instead, exactly like PreparedHidden.
    static bool bigOwnerHidden;
    static Rectangle bigOwnerRect;
    // f24 (§16): the settings dialog and the mini screen are mutually exclusive.
    // Dialog open => park the mini off-screen at 1% opacity (NEVER SW_HIDE: the
    // RDP host disconnects after ~15s), dialog closed => restore the full
    // 320x180 live window. This is an INDEPENDENT hide reason: like
    // ownerAutoHidden / bigOwnerHidden, the mini may only be on-screen when
    // ALL hide reasons have cleared. settingsHiddenRect is the geometry to
    // restore to (re-based to the current DSH owner if it moved meanwhile).
    static bool settingsHidden;
    static Rectangle settingsHiddenRect;
    static RECT lastOwnerRect;
    // f75：上一次观察到的 DSH 真实客户区（屏幕坐标），用于在「只拉窗口边框、
    // 不移动窗口」时也立刻发现尺寸变化并重建活动区。
    static Rectangle lastOwnerClientRect;
    static bool animating;
    // f66（用户 bug：点大窗 ✕ 缩回小屏 = 大窗瞬间消失 → 小屏先闪出来 → 大窗快照又弹出来缩一遍）：
    // EnterMini/EnterBig 在快照动画真正启动（animating=true）之前，有一段同步准备期：
    // FinishMini(keepHidden) 已经把 Mode 切成 "mini"、form 也已 SW_HIDE，但 animating 还是 false；
    // 这期间 PrepareForAnimation 的整屏抓图和 Application.DoEvents() 会把 1ms follow 定时器（以及
    // 200ms Poll）泵起来 → MiniShowWatchdog 看到「Mode=mini + !animating + 窗口不在屏上」→
    // ShowMiniWindow() 提前把真小屏放出来；随后 AnimateSnapshot 才弹出一张 大窗尺寸 的快照盖上去
    // 再做缩小动画 = 视频里 f587 mini 先出现、f588 大窗快照又弹回来。日志里紧跟在每次 collapse
    // 后面的 "watchdog: mini off-screen while should-show -> ShowMiniWindow" 就是这一枪。
    // switching = 切换准备期（从进入 EnterMini/EnterBig 到动画启动或直接返回），期间 follow/Poll
    // 一律跳过，绝不在这条缝里做任何「自愈显示 / 切模式 / 停靠」。
    static bool switching;
    static int lastOwnerMoveTick;
    static int lastBigLayoutTick;
    static int lastRegionTick;
    static int lastSuspendCheck;
    static int lastOwnerCheck;
    static int lastFocusFix;
    // f23: owner/cover 健康检查的连续失败起点。快速拖 DSH 顶栏时 DWM 会瞬时
    // cloak、GetWindowRect 会抖一帧；必须连续失败一段时间才允许收起小屏，
    // 否则一次坏采样就把小屏 Hide 掉，随后 FollowOwnerMove 因 ownerAutoHidden
    // 不再跟、条件又凑不齐 Restore，用户看到的是"小屏消失"。
    static int ownerBadSince;
    // f64（用户 bug：刚进 DSH 点设置 → 打开虚拟桌面 → 中间窗口模式闪几下 → 擦掉设置后
    // 绿点永远点不动、小屏永远不出来）：SyncVisibility 的 parked 早退分支和
    // RestoreFromSettings 的静默 return 都是一次性判据，状态一旦错位就再也没人
    // 把窗口拉回屏上。这个看门狗每 300ms 检查一次「本该显示却不在屏上」，重放
    // ShowMiniWindow 自愈。
    static int lastMiniWatchTick;
    // f30 fix 2: DSH-exit watchdog debounce. Poll() samples the DSH process every
    // 200ms; only a CONTINUOUS absence of >=4s counts as a real exit. A DSH
    // update/restart gap or a slow spawn resets the debounce instead of killing
    // the host; a single failed sample never triggers anything.
    static int dshGoneSince;
    // f56（用户 bug：虚拟桌面里 Edge 打不开 / 刚开的 Edge 被清理）：f55 把 KILLAPPS 前移到
    // 「首次检测 DSH 消失」那一帧，DSH 重启/更新时进程名短暂为空也会立刻误杀子会话应用。
    // 这里加一道 400ms（2 个 Poll 帧）确认：首次消失只 arm，不再立刻清理；下一轮仍是 gone
    // 且 >=400ms 才真正发 KILLAPPS。DSH 在窗口内回来则整段取消，旧应用保留。
    // 真正的退出（用户关 DSH 再进）远大于 400ms，f55 的残留修复完全保留。
    static bool dshKillArmed;
    const int DshKillConfirmMs = 400;
    // f41-fix (user bug: "DSH 退出后大窗还残留约 4 秒"): DSH 进程消失的那一刻，
    // 宿主的所有可见层（form + overlay 圆点 + 快照/peek 层）立刻隐藏，进程本身
    // 仍在后台静默等满 4s 防抖再退出（防抖时长不动，见 OwnerExitWatchdog）。
    // true = 视觉上已消失、仍在 armed 状态。若这 4s 内 DSH 进程重新出现（重启/
    // 更新的短暂间隙），RestoreAfterOwnerGone() 按当时模式把窗口恢复回来并清零，
    // 保证「DSH 回来了宿主却永久隐形」永远不会发生。
    static bool ownerGoneHidden;
    // f41-fix: 图标加载/应用失败只记一次日志，避免 ApplyWindowIcon 每次轮询刷屏。
    static bool iconWarnLogged;
    static bool miniReady;
    static System.Windows.Forms.Timer revealTimer;
    static int revealTicks;
    static string lastMiniRegionKey = "";
    static PictureBox resizePreview;
    static Bitmap resizeSnapshot;
    static System.Windows.Forms.Timer resizeHideTimer;
    static System.Windows.Forms.Timer animTimer;
    static Rectangle animFrom, animTo;
    static int animStart, animLen;
    static Action animDone;
    // f26: 小屏→大窗时，真实窗口（含 DWM 标题栏）原来是在快照动画最后一帧"啪"一下整块出现的。
    // DWM 非客户区不吃 Opacity（见 EnterBig 里 2834 附近的注释），快照层又不能和 Opacity 共存
    // （见 SnapshotOverlay 构造函数注释），所以标题栏只能用「快照层窗口 Region 卷帘」露出来：
    // 快照一直铺满整块画布，每帧把标题栏那条矩形从快照的 Region 里排除掉，下面的真实标题栏
    // 就从上沿往下"摊开"出现；客户区仍被快照盖着，窗口尺寸/客户区/RDP 全程不变（不重排、不闪白）。
    static System.Windows.Forms.Timer titleRevealTimer;
    static SnapshotOverlay titleRevealSnap;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int l, r, t, b; }
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS m);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    // f26: 同名 API 的 RECT 版（DWMWA_EXTENDED_FRAME_BOUNDS 要 RECT 结构），
    // 用来拿「用户真正看到的窗体外框」，排除 Sizable 窗口那圈不可见的拖拽边框。
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    static extern int DwmGetRectAttr(IntPtr hwnd, int attr, out RECT value, int size);
    static object ocx;
    static string LastState = "";
    // f34 fix: 最近一次轮询读到的 RDP 连接状态（ocx.Connected：1=已连接、2=连接中）。
    // Poll() 每次刷新；RestoreFromSettings 的「画好才揭」恢复门用它与非空画面判据
    // 一起判定 RDP 是否就绪，判据与 Poll()/Status() 完全同源。
    static int RdpState = -1;
    // f34 fix 2 (QA 复核): RdpState 翻到 1 的时刻。恢复门用它要求连接已稳定
    // ≥600ms 才允许立即恢复 —— 覆盖「Connected 刚翻 1 但首帧未画」的窄带
    // （localhost 上首帧通常 <200ms 到达；TickMiniReveal 注释自证「头 1.2 秒
    // RDP 首帧可能是黑的」，时间门是 f33 既定哲学）。1→0→1 抖动会正确重置。
    static DateTime rdpOneSince = DateTime.MinValue;
    // f60/点图标：每次成功连上子会话都排队一次 FIXEDGE（幂等），让手动点 Edge
    // 图标也走 %LOCALAPPDATA%\EdgeVD 独立 profile。只在 PING 确证管道可用后才入队，
    // 连上/重登/Edge 升级重建 .lnk 都能自愈；旧 guestkey 收到会静默忽略，无害。
    static bool edgeShortcutFixPending = false;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL
    {
        public uint Flags; public uint Type;
        public string TargetName; public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize; public IntPtr CredentialBlob;
        public uint Persist; public uint AttributeCount; public IntPtr Attributes;
        public string TargetAlias; public string UserName;
    }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CredReadW")]
    static extern bool CredRead(string target, uint type, uint flags, out IntPtr cred);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr cred);
    [DllImport("wtsapi32.dll")] static extern bool WTSGetChildSessionId(out uint id);

    // f74：WTSEnumerateProcessesEx 只枚举指定会话，单次 <1ms，比 Process.GetProcessesByName
    // 全表扫描轻得多，可以 15ms 轮一次，把 CrossDeviceResume 的存活时间压到 1~2 帧内。
    [StructLayout(LayoutKind.Sequential)]
    struct WTS_PROCESS_INFO_EX
    {
        public int SessionId;
        public int ProcessId;
        public IntPtr pProcessName;
        public IntPtr pUserSid;
        public int NumberOfThreads;
        public int HandleCount;
        public int PagefileUsage;
        public int WorkingSetSize;
        public int PeakWorkingSetSize;
        public long UserTime;
        public long KernelTime;
    }
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WTSEnumerateProcessesExW")]
    static extern bool WTSEnumerateProcessesEx(IntPtr hServer, ref uint pLevel, int SessionId, out IntPtr ppProcessInfo, out uint pCount);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr pMemory);
    // f70：旧版 guestkey 正在子会话里跑（文件被锁无法覆盖）时，结束那个子会话，
    // 下次 ConnectToChildSession 会拉起新会话并让 Startup 快捷方式启动新版 guestkey。
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern IntPtr WTSOpenServer(string name);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSLogoffSession(IntPtr hServer, int sessionId, bool wait);
    [DllImport("wtsapi32.dll")] static extern void WTSCloseServer(IntPtr hServer);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    const int SW_HIDE = 0, SW_SHOW = 5, SW_SHOWNOACTIVATE = 4;

    // ---- 无边框小屏 / 大窗 两套形态 ----
    static string UiPath = Path.Combine(Dir, "ui.json");
    static string ViewPath = Path.Combine(Dir, "view.json");
    static string Mode = "big";                  // big = 现在这个窗口；mini = 无边框小屏
    public static bool IsMiniMode { get { return Mode == "mini"; } }
    public static bool IsBigMode { get { return Mode == "big"; } }
    public static bool IsPreparedHidden { get { return PreparedHidden; } }
    static Rectangle MiniRect = Rectangle.Empty; // 小屏位置（屏幕坐标）
    static Rectangle MiniArea = Rectangle.Empty; // 允许活动的范围（屏幕坐标）
    // 前端上报的 area 是「当时 DSH 窗口位置 + 正文区偏移」。DSH 被拖动后，
    // 某些 Chromium 版本 window.screenX 更新滞后，绝对坐标会把小屏带回旧位置。
    // 这里把 area 存成相对 DSH 主窗的本地坐标，移动时只做一次平移，避免双重位移。
    static Rectangle AreaBase = Rectangle.Empty;
    static Point AreaBaseOwner = Point.Empty;
    static bool AreaBaseSet;
    // f70：前端上报的「顶栏高度 / 视口高度」千分比（缩放无关）。-1 = 未上报（旧前端）。
    static int AreaTopFrac = -1;
    // f75：顶栏高度的宿主物理像素（一旦从 report 算出就固定为绝对值）。
    // 窗口只有宽度/高度变化时，顶栏的物理高度不变；如果按比例随高度重算，
    // 缩高窗口会把小屏允许区顶界越算越低。活动区宽高则每帧直接从 DSH 真实
    // 客户区取，完全不依赖前端在 resize 期间是否成功上报。
    static int AreaTopPx = -1;
    static int lastAreaCanonLogTick;
    // handoff §new: the mini window itself is positioned from an ABSOLUTE
    // offset to the DSH owner, not by accumulating per-frame deltas. A missed
    // timer tick during a fast drag then self-corrects on the next tick
    // instead of lagging / drifting (the "mini swings outside DSH" symptom).
    static Point miniOwnerOffset;
    static bool miniOffsetSet;
    // f76: miniOwnerOffset = 用户“原本想要”的相对位置（intended offset）；
    // 宿主为贴住缩窄后的 DSH 右边框所做的临时 ClampMini 不改它。
    // 大窗缩回小屏时若按 intended offset 算出的位置被临时夹紧，
    // 保留 offset 让右边框再拉宽时能自动回到原位；仅显式 reset/用户拖小屏才重写 offset。
    static bool preserveIntendedOnFinishMini;
    // f25/C: 前端通过 /view 的 reset:true 显式给了一块小屏矩形（例如从设置里打开、
    // 或首次摆位）时，这一轮 EnterMini 必须尊重它，不能让「大窗缩回按 owner+偏移
    // 重算」这条新逻辑把它覆盖掉。置位后由 ComputeMiniRect 消费并清零。
    static bool explicitMiniRect;
    static string UiStamp = "";
    static MiniOverlay overlay;
    static SnapshotOverlay animSnapshot;   // mini→big 时盖住 RDP 控件，避免逐帧 resize 闪白
    static SnapshotOverlay settingsPeek;   // 设置打开时，盖在小屏被卡片挡住的那块上面的静态切片
    static string settingsPeekKey = "";
    static bool animAxWasVisible;
    static bool animRestoreHost;
    static IntPtr dshOwner = IntPtr.Zero;
    const int MiniW = 320, MiniH = 180;
    // f28 fix 3: one radius for the big window's four visible corners. The DWM
    // WCP_ROUND window (log: corner hr=0) rounds the real title bar at this radius;
    // the zoom snapshot used 10 while the real window used the DWM radius, so the
    // title bar corners and the desktop corners did not meet. Both now use this
    // constant. Safe to tune here only if the user's DWM radius differs.
    const int BigCornerRadius = 14;

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int idx, int val);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr val);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr h, bool enable);
    const int GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;
    const int WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_APPWINDOW = 0x00040000;
    const int WS_THICKFRAME = 0x00040000;
    const uint SWP_FRAMECHANGED = 0x0020, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOCOPYBITS = 0x0100;

    // 找 DSH 主窗口：小屏挂在它下面当「owned window」，DSH 在前它就在前，DSH 最小化它跟着走
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    const uint GW_HWNDPREV = 3;
    // f57：GW_HWNDNEXT / GetWindow 的 z 序幂等判定随 ParkBigBehindOwner 一起删除 ——
    // 大窗在「设置开着 / 没开」时不再有任何 z 序写入（§29）。
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc proc, IntPtr mod, uint tid);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    // f28 fix 1: synthesize key-ups in the HOST when a global hotkey steals focus
    // mid-combo. KEYEVENTF_KEYUP = 2; never used to inject key-downs.
    [DllImport("user32.dll")] static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    const byte VK_SHIFT = 0x10, VK_CONTROL = 0x11;
    const uint KEYEVENTF_KEYUP = 0x0002;
    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }


    // 跟 DSH 用同一个 AppUserModelID：任务栏里跟 DSH 合成一个按钮（悬停出缩略图），
    // 不再单独占一格。
    // f58：用户要求「虚拟桌面这个子线程的图标，直接把图标去掉」—— 宿主窗口/进程**不再**
    // 使用 dsh.ico（鲸鱼）：任务管理器「应用」里 DeepSeek Harness 展开后的那个子项（dsvd.exe）
    // 不再贴鲸鱼图标。**保留** SetCurrentProcessExplicitAppUserModelID(HostAumid)：任务栏仍与
    // DSH 合并（用户只要去掉重复图标，不要改任务栏分组行为）。AUMID 与图标是两件事 ——
    // 之前注释里「图标也用 DSH 那套」那句已随 f58 作废。
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SetCurrentProcessExplicitAppUserModelID(string appId);
    const string HostAumid = "electron.app.DeepSeek Harness";

    /// <summary>
    /// f69：动态读取任务栏上「正在运行的 DSH」按钮的真实 AppUserModelID。
    /// <para>
    /// 背景（150% DPI 的「三口一头牛」截图）：任务栏上出现两个鲸鱼图标 —— 左边高亮的
    /// 运行组（DSH 本体）和右边固定的旧快捷方式组。宿主硬编码的 HostAumid 只和那个
    /// 固定快捷方式一致，小屏放大成窗口模式后宿主带着 APPWINDOW 出现在任务栏，就落进
    /// 了「固定快捷方式」那一组，和正在运行的 DSH 分成了两个按钮。
    /// </para>
    /// <para>
    /// 修法：Win11 任务栏的 UIA 树里，每个任务栏按钮的 AutomationId 就是
    /// 「Appid: &lt;真实 AUMID&gt;」（本机实测：DeepSeek Harness 运行按钮 →
    /// "Appid: electron.app.DeepSeek Harness"；已固定按钮的名字里带「已固定」/
    /// "pinned"）。启动时（尚未创建任何窗口之前）遍历任务栏，找到名字含
    /// "DeepSeek Harness" 且不是「已固定」的运行按钮，取它的 Appid 作为本进程 AUMID，
    /// 这样任何机器上都能和 DSH 正在运行的那一组合并。找不到/读不到时回退 HostAumid。
    /// </para>
    /// </summary>
    static string ResolveHostAumidFromTaskbar()
    {
        try
        {
            var root = System.Windows.Automation.AutomationElement.RootElement;
            if (root == null) return null;
            var trayCond = new System.Windows.Automation.PropertyCondition(
                System.Windows.Automation.AutomationElement.ClassNameProperty, "Shell_TrayWnd");
            var tray = root.FindFirst(System.Windows.Automation.TreeScope.Children, trayCond);
            if (tray == null) return null;
            var all = tray.FindAll(System.Windows.Automation.TreeScope.Descendants,
                System.Windows.Automation.Condition.TrueCondition);
            string fallback = null;
            foreach (System.Windows.Automation.AutomationElement e in all)
            {
                try
                {
                    string cls = e.Current.ClassName ?? "";
                    if (cls.IndexOf("TaskListButton", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    string aid = e.Current.AutomationId ?? "";
                    if (!aid.StartsWith("Appid: ", StringComparison.OrdinalIgnoreCase)) continue;
                    string appid = aid.Substring(7).Trim();
                    if (appid.Length == 0) continue;
                    string name = e.Current.Name ?? "";
                    if (name.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    // 已固定（没有在运行）的快捷方式按钮：它的 AUMID 可能正是旧的、和运行组对不上的那个，跳过。
                    if (name.IndexOf("已固定", StringComparison.Ordinal) >= 0) continue;
                    if (name.IndexOf("pinned", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    // 运行中的按钮名形如「DeepSeek Harness - 1 个运行窗口」/ "... - 1 running window"。
                    if (name.IndexOf("运行窗口", StringComparison.Ordinal) >= 0
                        || name.IndexOf("running window", StringComparison.OrdinalIgnoreCase) >= 0)
                        return appid;
                    if (fallback == null) fallback = appid;
                }
                catch { }
            }
            return fallback;
        }
        catch (Exception e)
        {
            try { W_("aumid uia resolve failed " + e.GetType().Name + " " + e.Message); } catch { }
            return null;
        }
    }
    /* f58：图标总开关（一行可回滚）。
         false = 不加载 dsh.ico、不设 form.Icon、form.ShowIcon=false、不发 WM_SETICON（0x80），
                 且 build 脚本不再 /win32icon:dsh.ico（exe 不再嵌鲸鱼图标）。
         true  = 恢复 f57 行为（鲸鱼图标）。
       注意：tools\dsh.ico 文件与 package.json 的 files 保留不动，免得旧构建脚本/包里缺文件。 */
    const bool UseDshIcon = false;
    // f40: 窗口标题与 DSH 主进程名统一为 "DeepSeek Harness"，任务管理器/Alt+Tab 不再暴露自制身份；
    // 全仓已 grep 确认无逻辑依赖旧标题"DSH 虚拟桌面"（FindWindowEx 均按类名，guestkey 只写日志不比对）。
    const string Title = "DeepSeek Harness";

    [STAThread]
    static void Main(string[] args)
    {
        Directory.CreateDirectory(Dir);
        // 单实例闸门：插件状态文件偶尔会把“还活着的旧宿主”看成已退出，
        // 再点一次放大/打开就可能拉起第二个 dsvd，屏幕上同时出现小屏+大窗，
        // 动画期间看起来就是“弹两次、几道白东西乱闪”。第二个进程直接退出。
        bool createdNew;
        singleInstance = new Mutex(true, @"Local\dsh-virtual-desktop-dsvd", out createdNew);
        if (!createdNew)
        {
            try { singleInstance.Dispose(); } catch { }
            return;
        }
        // WinForms 的 Timer 默认被系统压在 ~15.6ms 一帧；动画要 60fps 必须先把定时器精度抬到 1ms。
        try { timeBeginPeriod(1); } catch { }
        try { File.Delete(LogPath); } catch { }
        try { File.Delete(HideFlag); } catch { }
        // f69：不再只信硬编码的 HostAumid —— 从任务栏上正在运行的 DSH 按钮动态取真实 AUMID，
        // 任何机器上本进程都跟 DSH 的运行组进同一格（回退 HostAumid）。
        string hostAumid = HostAumid;
        try
        {
            string resolvedAumid = ResolveHostAumidFromTaskbar();
            if (!string.IsNullOrEmpty(resolvedAumid)) hostAumid = resolvedAumid;
            W_("f69 aumid=" + hostAumid + (hostAumid == HostAumid ? " (default)" : " (resolved from taskbar DSH button)"));
        }
        catch (Exception e) { W_("aumid resolve failed " + e.Message); }
        try { SetCurrentProcessExplicitAppUserModelID(hostAumid); } catch (Exception e) { W_("aumid failed " + e.Message); }

        bool probe = false;
        bool startHidden = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--probe": probe = true; break;
                case "--full": WindowMode = "full"; break;
                case "--hidden": startHidden = true; break;
                case "--w": if (i + 1 < args.Length) W = int.Parse(args[++i]); break;
                case "--h": if (i + 1 < args.Length) H = int.Parse(args[++i]); break;
            }
        }

        LoadSettings();
        LoadView();
        suspended = Mode == "big" && File.Exists(SuspendFlag);
        // f24/§16: in mini mode the suspend flag now means "a settings dialog is
        // open". NEVER delete it at startup — the host is restarted by settings
        // "Apply" while the dialog is still open, and the front-end will not
        // re-send the same {on:true} (its dedupe key is unchanged), so a deleted
        // flag would leave the mini on top of the settings card until the user
        // closes and reopens settings. Honor it from the very first frame.
        // (The 0.5.10 "打不开" guard is covered by the front-end's first
        // syncSuspend() which always posts because suspendOn starts as null.)
        settingsHidden = Mode == "mini" && (File.Exists(SuspendFlag) || File.Exists(PageFlag));
        // 不能再在启动时删 settings-panel.json：设置可能正开着，
        // 删掉后宿主就永远读不到卡片矩形，小屏会整块压到设置上。
        W_("settings: " + W + "x" + H + " quality=" + Quality + " priority=" + Priority + " smart=" + SmartSize);
        // f65：把 DPI 换算系数写进日志，以后任何一台上报日志就能判断动画几何是否走了缩放分支，
        // 不需要再靠录屏逐帧看。
        W_("f66 dpi scale=" + DpiFix.Scale.ToString("0.###") + " src=" + DpiFix.Source + " logicalScreen=" + SystemInformation.VirtualScreen);

        if (!LoadCred())
        {
            W_("没有可用凭据，需要先登录一次");
            Status(false, 0, "no-credential");
            if (!probe) MessageBox.Show("还没有保存过密码，请先在 DSH 里完成一次登录。", "DSH 虚拟桌面");
            return;
        }
        if (probe) { W_("credential ok user=" + User + " pwlen=" + Pwd.Length); Console.WriteLine("ok user=" + User + " w=" + W + " h=" + H + " quality=" + Quality); return; }

        StartHidden = startHidden;
        if (StartHidden)
        {
            // 不能把窗口真正 SW_HIDE：RDP ActiveX 在隐藏的宿主里约 15 秒就会自己断连。
            // 这里保持 Show 状态，但 Opacity=0 且挪到屏幕外，等 /show 再放回小屏位置。
            Visible = false;
            PreparedHidden = true;
            try { File.WriteAllText(HideFlag, "1", Encoding.UTF8); } catch { }
        }

        // f41/功能C（P2）：清掉上个 DSH 会话残留的命令/回执。新宿主 lastCmdSeq=0，
        // 只靠 seq 比较挡不住「残留文件是最后一条命令」的重放（重启即重复点击）。
        try { File.Delete(CmdPath); } catch { }
        try { File.Delete(ResultPath); } catch { }

        // f41/功能C（T04）：开局先把 guestkey.exe 部署/更新到 %APPDATA%\dsh-virtual-desktop，
        // 并用版本戳 + guestkey.log 的 build 行判断子会话里跑的是不是新版。
        // 位置：凭据已就绪、窗口/子会话还没建立之后 —— 子会话一登录就会拉起它，
        // 所以复制必须早于 Run()（--probe 分支已在上面 return，不会误部署）。
        DeployGuestKey();

        ApplyPriority();
        try { Run(); }
        catch (Exception e)
        {
            try
            {
                File.WriteAllText(Path.Combine(Dir, "crash.txt"),
                    e.GetType().FullName + "\r\n" + e.Message + "\r\n" + e.StackTrace + "\r\n" + e.InnerException);
            }
            catch { }
            throw;
        }
    }

    // ---------------- 设置 ----------------
    static void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) { SaveSettings(); return; }
            string t = File.ReadAllText(SettingsPath, Encoding.UTF8);
            W = GetInt(t, "width", W); H = GetInt(t, "height", H);
            Quality = GetStr(t, "quality", Quality);
            Priority = GetStr(t, "priority", Priority);
            WindowMode = GetStr(t, "windowMode", WindowMode);
            SmartSize = GetInt(t, "smartSizing", 1) == 1;
        }
        catch (Exception e) { W_("settings load failed " + e.Message); }
    }

    static void SaveSettings()
    {
        try
        {
            string json = "{\"width\":" + W + ",\"height\":" + H +
                          ",\"quality\":\"" + Quality + "\"" +
                          ",\"priority\":\"" + Priority + "\"" +
                          ",\"windowMode\":\"" + WindowMode + "\"" +
                          ",\"smartSizing\":" + (SmartSize ? 1 : 0) + "}";
            File.WriteAllText(SettingsPath, json, Encoding.UTF8);
        }
        catch { }
    }

    static int GetInt(string json, string key, int def)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?\\d+)");
        int v; if (m.Success && int.TryParse(m.Groups[1].Value, out v)) return v;
        return def;
    }
    static string GetStr(string json, string key, string def)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : def;
    }

    static void ApplyPriority()
    {
        try
        {
            var p = Process.GetCurrentProcess();
            switch (Priority)
            {
                case "high": p.PriorityClass = ProcessPriorityClass.High; break;
                case "normal": p.PriorityClass = ProcessPriorityClass.Normal; break;
                case "belowNormal": p.PriorityClass = ProcessPriorityClass.BelowNormal; break;
                default: p.PriorityClass = ProcessPriorityClass.AboveNormal; break;
            }
            W_("priority=" + p.PriorityClass);
        }
        catch (Exception e) { W_("priority failed " + e.Message); }
    }

    static bool LoadCred()
    {
        foreach (var target in new[] { "TERMSRV/localhost", "TERMSRV/127.0.0.1", "TERMSRV/" + Environment.MachineName })
        {
            IntPtr p;
            if (!CredRead(target, 1, 0, out p)) continue;
            try
            {
                var c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
                User = c.UserName;
                Pwd = c.CredentialBlobSize > 0 ? Marshal.PtrToStringUni(c.CredentialBlob, (int)(c.CredentialBlobSize / 2)) : null;
                W_("credential target=" + target + " user=" + User + " pwlen=" + (Pwd == null ? 0 : Pwd.Length));
                if (!string.IsNullOrEmpty(Pwd)) return true;
            }
            finally { CredFree(p); }
        }
        return false;
    }

    // ---------------- 宿主 ----------------
    static bool childDpiLogged;
    static int hostDpiPct = 100;
    static void Run()
    {
        // 关键：子会话桌面始终用「宿主物理整屏分辨率 + 宿主 DPI 缩放」，
        // 窗口再把它缩放进来。这样图标大小/网格位置和主桌面一一对应，
        // 不会因为远端只有 640×360 被 Windows 重排，也不会在 150% 屏幕上
        // 因为远端 100% 缩放导致图标比主屏小一圈、位置对不上（f71）。
        var bounds = Screen.PrimaryScreen.Bounds;
        var work = Screen.PrimaryScreen.WorkingArea;
        int hostPhysW = DpiFix.PhysicalWidth;
        int hostPhysH = DpiFix.PhysicalHeight;
        if (hostPhysW <= 0) hostPhysW = (int)Math.Round(bounds.Width * DpiFix.Scale);
        if (hostPhysH <= 0) hostPhysH = (int)Math.Round(bounds.Height * DpiFix.Scale);
        int rw = W > 0 ? W : hostPhysW;
        int rh = H > 0 ? H : hostPhysH;
        W_("host screen logical=" + bounds.Width + "x" + bounds.Height + " physical=" + hostPhysW + "x" + hostPhysH + " dpiScale=" + DpiFix.Scale.ToString("0.###") + " remoteDesktop=" + rw + "x" + rh);
        bool bootMini = Mode == "mini";
        int cw = bootMini ? (MiniRect.Width > 100 ? MiniRect.Width : MiniW)
                         : (WindowMode == "full" ? work.Width : 640);
        int ch = bootMini ? (MiniRect.Height > 100 ? MiniRect.Height : MiniH)
                         : (WindowMode == "full" ? work.Height : 360);
        W = rw; H = rh;

        form = new HostForm();
        form.Text = Title;
        // f58：UseDshIcon=false ⇒ 整段跳过（不读 dsh.ico、不设 form.Icon、不开 ShowIcon）。
        if (!UseDshIcon)
        {
            form.ShowIcon = false;
            W_("window icon: disabled (f58 UseDshIcon=false, no dsh.ico / no WM_SETICON; taskbar AUMID kept)");
        }
        else   // f58：UseDshIcon=true 时才走 f56/f57 的「加载 dsh.ico」老逻辑（保留以便一行回滚）
        try
        {
            var icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dsh.ico");
            // f41-fix: 任务管理器/标题栏出现"禁止符"默认图标，最常见的原因就是这里
            // 静默失败 —— 旧代码 dsh.ico 不存在时一个字都不记，用户只看到默认图标。
            // 现在「文件缺失 / 解析失败 / 32x32 降级 / 应用成功」都留日志，真机可直接判读。
            if (File.Exists(icoPath))
            {
                try { appIcon = new Icon(icoPath); }
                catch (Exception ie)
                {
                    // 带 256px PNG 压缩层的 .ico，个别环境下 Icon(string) 会抛
                    // ArgumentException / OutOfMemoryException；用显式尺寸再试一次。
                    W_("window icon load failed: " + icoPath + " " + ie.Message);
                    try
                    {
                        appIcon = new Icon(icoPath, 32, 32);
                        W_("window icon fallback 32x32 ok: " + icoPath);
                    }
                    catch (Exception ie2)
                    {
                        appIcon = null;
                        W_("window icon load failed: " + icoPath + " 32x32 " + ie2.Message);
                    }
                }
                if (appIcon != null)
                {
                    form.Icon = appIcon;
                    form.ShowIcon = true;
                    W_("window icon loaded: " + icoPath + " " + appIcon.Width + "x" + appIcon.Height);
                }
            }
            else W_("window icon load failed: not found " + icoPath + " (fallback: default form icon / exe icon)");
        }
        catch (Exception e) { W_("icon failed " + e.Message); }
        form.StartPosition = FormStartPosition.Manual;
        if (bootMini)
        {
            var mr = MiniRect.Width > 100 ? MiniRect : new Rectangle(work.Right - MiniW - 40, work.Bottom - MiniH - 40, MiniW, MiniH);
            form.Location = new Point(mr.X, mr.Y);
        }
        else form.Location = new Point(work.Left + (work.Width - cw) / 2, work.Top + (work.Height - ch) / 2);
        form.BackColor = bootMini ? Color.FromArgb(246, 246, 248) : Color.Black;
        form.ClientSize = new Size(cw, ch);
        // 窗口模式默认客户区 640×360（16:9，1920 桌面的 1/3 缩放），
        // 窗口不大，但远端仍是完整 1920 桌面，图标行列和主桌面一致。
        if (!bootMini && WindowMode != "full")
        {
            form.ClientSize = new Size(640, 360);
            var wa = Screen.PrimaryScreen.WorkingArea;
            form.Location = new Point(wa.Left + (wa.Width - form.Width) / 2, wa.Top + (wa.Height - form.Height) / 2);
        }
        form.MinimumSize = bootMini ? Size.Empty : new Size(480, 300);
        form.MaximizeBox = !bootMini;
        form.MinimizeBox = !bootMini;
        if (bootMini) form.FormBorderStyle = FormBorderStyle.None;
        form.ShowInTaskbar = !bootMini;
        form.TopMost = false;                    // 不压主屏：Alt+Tab 能切回去
        if (PreparedHidden)
        {
            form.Opacity = 0.01;
            form.ShowInTaskbar = false;
        }
        W_("remote " + rw + "x" + rh + " window " + cw + "x" + ch + " mode=" + WindowMode + " view=" + Mode);

        ax = new AxRdp("8B918B82-7985-4C24-89DF-C33AD2BBFBCD");
        ax.Dock = DockStyle.Fill;
        ax.BackColor = Color.Black;
        form.Controls.Add(ax);
        form.ResizeBegin += (s, e) => BeginResizePreview();
        form.Resize += (s, e) =>
        {
            // f54：光标层跟客户区同帧走（几何没变时 FollowCursorLayer 里直接返回）
            FollowCursorLayer();
            if (Mode != "big" || animating || resizePreview != null || form.WindowState == FormWindowState.Minimized) return;
            int now = Environment.TickCount;
            if (now - lastBigLayoutTick < 33) return; // 拖动缩放时约 30fps 重排，别把 UI 线程堵死
            lastBigLayoutTick = now;
            ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
        };
        form.ResizeEnd += (s, e) =>
        {
            EndResizePreview();
            // f30 fix 1: a maximize can terminate the sizing modal loop with
            // WindowState already Maximized; recording form.Bounds then would
            // store the maximized bounds. Only the Normal state may be recorded.
            if (Mode == "big" && !animating && bootReady && form.WindowState == FormWindowState.Normal)
            {
                BigRect = form.Bounds;
                bigRectUser = true;
                ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
            }
        };
        form.Move += (s, e) => { if (Mode == "big" && !animating && form.WindowState == FormWindowState.Normal) BigRect = form.Bounds; FollowCursorLayer(); };
        // 设置已经开着时启动/显示小屏：先把卡片那块挖掉再 Show，
        // 避免第一帧先压到设置上、两百毫秒后才“沉下去”的闪跳。
        if (bootMini)
        {
            SettingsCut = ReadSettingsPanel();
            var forceHandle = form.Handle;
            ApplyMiniRegion(MiniW, MiniH);
            // 先把 owner 找准，Show 完立刻把宿主塞到 DSH 后面；否则 RDP 首帧
            // 还没画出来时，这块黑窗会先在 DSH 上面露 0.3~1.5 秒。
            FindDshOwner();
        }
        form.Opacity = 0.01;
        form.Show();
        // Show() 会先把 RDP 的黑底露一帧；马上藏起来，等 EnterMini 把它
        // 摆到 DSH 后面再真正显示。不能一直藏：RDP 需要窗口 visible 才会连。
        ShowWindow(form.Handle, SW_HIDE);
        // f32 fix: 启动阶段绝不能再 HWND_BOTTOM 压底。宿主稍后在 FinishMini 里被
        // 设为 DSH 的 owned window（GWLP_HWNDPARENT），Windows 强制 owned 永远在
        // owner 之上；这里压到底部后，下一次 SW_SHOWNOACTIVATE 首显会把窗口在
        // 栈底位置复活，系统为维持 owned-above-owner 会把 owner（DSH 主窗）一路
        // 拖到栈底 —— z-order 探针 16:48:22 观测到的 WorkBuddy > 豆包 > 宿主 >
        // DSH 正是这个形状。DSH 被钉在栈底后，任何新出现/取消最小化的窗口都会
        // 弹到 DSH 上层。SW_HIDE 已经把它从 z 序摘掉，遮黑首帧由 ShowMiniWindow
        // 首显阶段的 1% Opacity 承担（与 PreparedHidden 同一套手法），这里不再
        // 做任何 z-order 操作。

        Application.DoEvents();
        ApplyWindowIcon();
        ApplyCorners();
        DisableDwmTransitions();
        titleHook = new TitleDblHook();
        titleHook.AssignHandle(form.Handle);
        // f54：宿主启动即建好光标覆盖层（只建窗不 Show，等第一条视觉通知再 Show）
        EnsureCursorLayer();
        // f53/问题2：big+设置开着冷启动时，不 SW_HIDE（原问题复现 + §16.8 D2 断连风险），
        // 也不压到 DSH 之后（用户已否定），改为抬到 DSH 之上、保持可见。
        // 此时 Mode 已是 "big"（suspended 只在 big 为真；mini 走 EnterMini 不经这里）。
        form.Shown += (s, e) => { if (PreparedHidden) { form.Opacity = 0.01; form.ShowInTaskbar = false; ParkPrepared(); } else if (suspended) { EnsureBigVisibleInSettings(); HideOverlay(); } };
        if (bootMini) EnterMini(true);
        ax.CreateControl();
        if (!miniReady) ParkRdpSurface();
        Application.DoEvents();
        ax.TabStop = true;
        form.Activated += (s, e) => { if (Mode == "big") FocusRdp(); };
        // f27 fix 2: focus loss must drop any latched Alt/Win (global hotkeys such as
        // WeChat Alt+A switch foreground mid-press; avoid leaving the child holding Alt).
        // f28 fix 1: on focus loss, release ALL latched modifiers (Alt/Win to the
        // child via the pipe as before, plus a local key-up for Ctrl/Shift that the
        // global hotkey tool may have swallowed). This never swallows key-downs,
        // so WeChat's Ctrl+Shift+S itself still works.
        form.Deactivate += (s, e) => { ReleaseModifiersOnFocusLoss(); };
        Thread.Sleep(250);

        ocx = ax.GetOcx();
        if (ocx == null) { W_("no ocx"); Status(false, 0, "no-ocx"); return; }

        var ext = (IMsRdpExtendedSettings)ocx;
        Set(ocx, "Server", "localhost");
        Set(ocx, "UserName", User);
        Set(ocx, "Domain", Environment.MachineName);
        Set(ocx, "DesktopWidth", W);
        Set(ocx, "DesktopHeight", H);

        // f73：把宿主 DPI 缩放原样同步给子会话，通用任意 Windows 缩放档位。
        // f71/f72 曾用分档映射（150/175→150、≥176→200），175% 会被降成 150%、225/250/300/350% 会被降成 200%；
        // 实测 IMsRdpExtendedSettings.DesktopScaleFactor 接受 100–500 的任意整百分比（175/200/225/300/350 子会话
        // GDI 均精确回报对应百分比），所以直接把宿主百分比发给子会话，不再分档。
        // DeviceScaleFactor 只接受 100/140/180，取离宿主百分比最近的合法值（125→140、150→140、175→180、200+→180）。
        // 小于 100% 不是 Windows 可设置的系统缩放（设置界面最低 100%，RDP 属性 75 会抛 ArgumentException）：
        // 夹到 100 并记日志，绝不让异常影响后续其它属性/连接。
        try
        {
            int dpiPct = (int)Math.Round(DpiFix.Scale * 100.0);
            hostDpiPct = dpiPct;
            int dsfInt = Math.Max(100, Math.Min(500, dpiPct));
            uint dsf = (uint)dsfInt;
            uint devSf = dpiPct <= 120 ? 100u : (dpiPct <= 160 ? 140u : 180u);
            if (dsfInt != dpiPct)
                W_("ext.DesktopScaleFactor host " + dpiPct + "% out of RDP range 100-500 -> clamped " + dsfInt + "%");
            try
            {
                object vd = dsf;
                ext.put_Property("DesktopScaleFactor", ref vd);
                W_("ext.DesktopScaleFactor=" + dsf + " (host " + dpiPct + "%) -> " + ExtGet(ext, "DesktopScaleFactor"));
            }
            catch (Exception e) { W_("ext.DesktopScaleFactor=" + dsf + " failed " + e.GetType().Name + " " + e.Message); }
            try
            {
                object vv = devSf;
                ext.put_Property("DeviceScaleFactor", ref vv);
                W_("ext.DeviceScaleFactor=" + devSf + " -> " + ExtGet(ext, "DeviceScaleFactor"));
            }
            catch (Exception e) { W_("ext.DeviceScaleFactor=" + devSf + " failed " + e.GetType().Name + " " + e.Message); }
        }
        catch (Exception e) { W_("ext scale factor failed " + e.GetType().Name + " " + e.Message); }

        object adv = null;
        foreach (var n in new[] { "AdvancedSettings9", "AdvancedSettings8", "AdvancedSettings" })
        {
            try { adv = ocx.GetType().InvokeMember(n, System.Reflection.BindingFlags.GetProperty, null, ocx, null); if (adv != null) { W_("adv=" + n); break; } } catch { }
        }
        if (adv != null) ApplyAdvanced(adv);

        object t = true;
        try { ext.put_Property("ConnectToChildSession", ref t); } catch (Exception e) { W_("child flag failed " + e.Message); }
        try { ext.put_Property("EnableFrameBufferRedirection", ref t); } catch { }
        // RDP ActiveX 的 SmartSizing 在窗口缩小/还原时有个老 bug：画面会留在左上角 1:1 裁切。
        // 连接前打开 EnableZoom（不用改 ZoomLevel）可以强制它重新计算缩放。
        try { ext.put_Property("EnableZoom", ref t); W_("enableZoom ok"); } catch (Exception e) { W_("enableZoom failed " + e.Message); }
        W_("child=" + SafeGet(ext, "ConnectToChildSession") + " fb=" + SafeGet(ext, "EnableFrameBufferRedirection"));

        StartEarlyCrossDeviceGuard();
        try
        {
            ocx.GetType().InvokeMember("Connect", System.Reflection.BindingFlags.InvokeMethod, null, ocx, null);
            W_("Connect accepted");
        }
        catch (Exception e)
        {
            Exception ie = e; while (ie.InnerException != null) ie = ie.InnerException;
            W_("Connect failed 0x" + ie.HResult.ToString("X8") + " " + ie.Message);
            Status(false, 0, "connect-failed");
            MessageBox.Show("连接子会话失败：" + ie.Message, "DSH 虚拟桌面");
            return;
        }

        var timer = new System.Windows.Forms.Timer { Interval = 200 };
        timer.Tick += (s, e) => Poll();
        timer.Start();

        // 小屏贴身跟随：16ms 看一次 DSH 主窗位移，不再等 200ms 的 ui.json 轮询
        var follow = new System.Windows.Forms.Timer { Interval = 1 };
        follow.Tick += (s, e) =>
        {
            if (switching) return;   // f66：切换准备期（见 switching 注释）不跑自愈/跟随/停靠
            if (Mode == "mini")
            {
                int now = Environment.TickCount;
                if (now - lastOwnerCheck >= 40)
                {
                    lastOwnerCheck = now;
                    SyncOwnerState();
                }
                FollowOwnerMove();
                CheckUi();
                if (now - lastSuspendCheck >= 40)
                {
                    lastSuspendCheck = now;
                    SyncSuspend();
                }
                MiniShowWatchdog();
            }
        };
        follow.Start();

        // 大窗右上角的 X 不再真关：只缩回小屏。真关闭只走设置里的「关闭」（taskkill /F，不会进这里）
        form.FormClosing += (s, e) =>
        {
            if (Mode == "big" && Visible && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (animating) return;
                // f30 fix 1: never let the MAXIMIZED bounds enter BigRect. They are
                // the work area + invisible resize borders (wider than the work
                // area), so the next EnterBig's reuse check rejects them and the
                // big window falls back to the default centered 640x360 instead of
                // "where the user maximized it from". While maximized, WinForms'
                // RestoreBounds holds exactly those pre-maximize normal bounds.
                if (form.WindowState == FormWindowState.Normal)
                {
                    BigRect = form.Bounds; bigRectUser = true;
                }
                else if (form.WindowState == FormWindowState.Maximized && !form.RestoreBounds.IsEmpty)
                {
                    BigRect = form.RestoreBounds; bigRectUser = true;
                }
                W_("big X -> mini");
                EnterMini(true, true);
                return;
            }
            // f54：正式退出前释放光标覆盖层（动画表 + Draw 画布 + HWND）
            DisposeCursorLayer();
            try { ocx.GetType().InvokeMember("Disconnect", System.Reflection.BindingFlags.InvokeMethod, null, ocx, null); } catch { }
            Status(false, 0, "closed");
        };

        InstallKeyHook();
        bootReady = true;
        Application.Run(form);
    }

    static void InstallKeyHook()
    {
        keyProc = KeyHookProc;
        keyHook = SetWindowsHookEx(13, keyProc, GetModuleHandle(null), 0);
        W_("keyhook=" + (keyHook != IntPtr.Zero));
        var t = new Thread(() =>
        {
            while (true)
            {
                string cmd = keyQueue.Take();
                try
                {
                    using (var pipe = new System.IO.Pipes.NamedPipeClientStream(".", "dsvd_input", System.IO.Pipes.PipeDirection.Out))
                    {
                        pipe.Connect(250);
                        using (var sw = new StreamWriter(pipe)) { sw.WriteLine(cmd); sw.Flush(); }
                    }
                    guestAlive = true;
                }
                catch
                {
                    guestAlive = false;
                    // f27 fix 2: pipe dropped while Alt/Win was latched -> drop our state so
                    // the child cannot keep a modifier held across a reconnect. The queued
                    // ALTUP is harmless (a failed write just re-sets guestAlive=false; no loop).
                    ReleaseHeldKeys();
                }
            }
        });
        t.IsBackground = true; t.Start();
        keyQueue.Add("PING");
        var ping = new System.Windows.Forms.Timer { Interval = 3000 };
        ping.Tick += (s, e) =>
        {
            // f60/点图标：PING 探活确认通道可用后，在同一条 pipe 顺手补一次 FIXEDGE
            //（guestkey 侧幂等；不新开连接、不占 UI 线程额外预算）。
            // 必须排在 PING 入队之前判断：此刻 guestAlive 反映的是上一轮 PING 的结果，
            // 刚断线时它是 false → 本轮只发 PING，下一轮确活后再补 FIXEDGE，不会丢。
            if (edgeShortcutFixPending && guestAlive)
            {
                edgeShortcutFixPending = false;
                keyQueue.Add("FIXEDGE");
                W_("edge shortcut fix queued to child session (f60)");
            }
            keyQueue.Add("PING");
        };
        ping.Start();
    }

    static IntPtr KeyHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && form != null)
            {
                var k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                int msg = wParam.ToInt32();
                bool down = msg == 0x100 || msg == 0x104;
                bool up = msg == 0x101 || msg == 0x105;
                bool isAlt = k.vkCode == 0x12 || k.vkCode == 0xA4 || k.vkCode == 0xA5;
                bool isWin = k.vkCode == 0x5B || k.vkCode == 0x5C;
                // f28 fix 1: Ctrl (0x11/0xA2/0xA3) and Shift (0x10/0xA0/0xA1) are
                // tracked for latch/focus-loss release only. These keys are NEVER
                // swallowed: WeChat's global Ctrl+Shift+S must still fire.
                bool isCtrl = k.vkCode == 0x11 || k.vkCode == 0xA2 || k.vkCode == 0xA3;
                bool isShift = k.vkCode == 0x10 || k.vkCode == 0xA0 || k.vkCode == 0xA1;

                // f28 fix 1: latch Ctrl/Shift with no CallNextHookEx short-circuit.
                // A down seen under the big-window grab marks a release debt; when
                // foreground leaves the host the ups may be lost to the global
                // hotkey tool, so ReleaseModifiersOnFocusLoss() sends them locally.
                if (isCtrl || isShift)
                {
                    if (down)
                    {
                        if (Mode == "big" && Visible && !suspended && guestAlive &&
                            GetForegroundWindow() == form.Handle)
                            modsGrabbedByBig = true;
                        if (isCtrl) ctrlDown = true; else shiftDown = true;
                    }
                    else if (up)
                    {
                        if (isCtrl) ctrlDown = false; else shiftDown = false;
                    }
                }
                // f28 fix 1: foreground was stolen mid-combo (global hotkey / Alt+Tab)
                // after a Ctrl/Shift down was grabbed by the big window. Release the
                // debt once here as a backstop for the form.Deactivate handler.
                if (modsGrabbedByBig && (ctrlDown || shiftDown))
                {
                    IntPtr fgNow = GetForegroundWindow();
                    if (fgNow != IntPtr.Zero && fgNow != form.Handle)
                        ReleaseModifiersOnFocusLoss();
                }

                // f27 fix 2 (core): a latched modifier MUST be released on its key-up
                // no matter where focus went / whether the guest pipe is alive / which
                // mode we are in. WeChat Alt+A (any global hotkey) steals focus between
                // Alt-down and Alt-up; the old code only emitted ALTUP while
                // big+focused+guestAlive all still held, so altDown stayed latched and
                // the child kept Alt held down (sticky Alt / "stuck in desktop").
                // Do this BEFORE the gated block so the release can never be skipped.
                // We swallowed the matching down, so swallow the up as well.
                if (up && ((isAlt && altDown) || (isWin && winDown)))
                {
                    if (isAlt && altDown) { altDown = false; keyQueue.Add("ALTUP"); }
                    else if (isWin && winDown) { winDown = false; keyQueue.Add("WINUP"); }
                    return (IntPtr)1;
                }

                if (Mode == "big" && Visible && !suspended && guestAlive)
                {
                    IntPtr fg = GetForegroundWindow();
                    if (fg == form.Handle || fg == IntPtr.Zero)
                    {
                        // Win：只进子会话
                        if (isWin)
                        {
                            if (down && !winDown) { winDown = true; keyQueue.Add("WIN"); }
                            return (IntPtr)1;
                        }

                        // Alt / Alt+Tab / Alt+F4：整组送进子会话，本机不响应
                        if (isAlt)
                        {
                            if (down && !altDown) { altDown = true; keyQueue.Add("ALTDOWN"); }
                            return (IntPtr)1;
                        }
                        if (altDown && k.vkCode == 0x09) // Tab
                        {
                            if (down) keyQueue.Add("TABDOWN");
                            else if (up) keyQueue.Add("TABUP");
                            return (IntPtr)1;
                        }
                        if (altDown && k.vkCode == 0x73) // F4
                        {
                            if (down) keyQueue.Add("F4DOWN");
                            else if (up) keyQueue.Add("F4UP");
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(keyHook, nCode, wParam, lParam);
    }

    static void ReleaseHeldKeys()
    {
        try
        {
            if (winDown) { winDown = false; keyQueue.Add("WINUP"); }
            if (altDown) { altDown = false; keyQueue.Add("ALTUP"); }
        }
        catch { }
        // f28 fix 1: Ctrl/Shift have no pipe command (guestkey.exe cannot be
        // changed this round), so "releasing" them here just drops our latch.
        // The local key-up synthesis lives in ReleaseModifiersOnFocusLoss().
        ctrlDown = false;
        shiftDown = false;
        modsGrabbedByBig = false;
    }

    /// <summary>
    /// f28 fix 1: focus was stolen from the big window mid-combo (WeChat
    /// Ctrl+Shift+S, Alt+Tab, another app). Release every modifier latch: Alt/Win
    /// go to the child through the existing pipe commands, Ctrl/Shift get a local
    /// KEYUP so the host keyboard state cannot stay stuck. Key-downs are never
    /// swallowed, so global screenshot hotkeys keep working.
    /// f29 fix 3: Ctrl/Shift key-ups are synthesized ONLY when that modifier was
    /// actually grabbed by the big window (modsGrabbedByBig); otherwise this is
    /// a no-op for them, so the mini-appear flow (mini mode) can never emit any
    /// synthetic key event at all.
    /// </summary>
    static void ReleaseModifiersOnFocusLoss()
    {
        bool c = false, s = false;
        try
        {
            // f29 fix 3: only synthesize key-ups for modifiers that were actually
            // GRABBED by the big window (modsGrabbedByBig). ctrlDown / shiftDown
            // latch Ctrl/Shift SYSTEM-WIDE, so the old code injected a synthetic
            // Ctrl/Shift key-up whenever this form deactivated while the user was
            // holding the key in some OTHER application (Doubao / WorkBuddy / IME)
            // -- exactly during the settings-close + host-spawn focus churn where
            // the user saw every open window re-stack above DSH. The latch can
            // only be set while Mode=="big" AND the host holds the foreground, so
            // in mini mode this now never injects anything. A "time since last
            // down" window was considered and rejected: it would also skip the
            // legit release of a modifier the user has been holding inside the
            // big window for a long time before focus left (the original f28
            // stuck-key case). Alt/Win releases stay on the child-session pipe
            // (guestkey.cs) and were never able to touch the main desktop.
            bool grabbed = modsGrabbedByBig;
            c = grabbed && ctrlDown;
            s = grabbed && shiftDown;
            if (c || s || grabbed)
                W_("focus loss release grabbed=" + grabbed + " ctrl=" + c + " shift=" + s + " mode=" + Mode);
            // Clear the re-entry guard BEFORE injecting: keybd_event raises a
            // key-up that our own low-level hook observes.
            modsGrabbedByBig = false;
            if (c) keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            if (s) keybd_event(VK_SHIFT, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
        ReleaseHeldKeys();   // existing WINUP/ALTUP + latch clear
    }

    // f74：在子会话登录的十几秒空窗里，由宿主（session 1，同一用户）抢先盯住
    // CrossDeviceResume.exe。实测 Windows 会在 explorer 启动后约 1s 由 sihost.exe 拉起
    // 它，而用户级启动项（Startup 快捷方式 / HKCU Run / RDP StartProgram）会被系统
    // 延迟 10~20s 才执行 —— 这期间如果该进程在子会话里初始化失败/弹报错框，guestkey
    // 还没启动，没人关。dsvd 在 Connect 前就起一个 40ms 轮询线程，只要 WTS 报告了
    // 子会话 ID，发现该会话里的 CrossDeviceResume 立即结束（同用户同会话，无需管理员），
    // 把「弹框」掐在进程阶段；guestkey 启动后由 DIALOGGUARD 继续兜底。
    static bool earlyGuardRunning;
    static void StartEarlyCrossDeviceGuard()
    {
        if (earlyGuardRunning) return;
        earlyGuardRunning = true;
        try
        {
            var t = new Thread(() =>
            {
                int start = Environment.TickCount;
                int mySid = Process.GetCurrentProcess().SessionId;
                int killed = 0;
                bool sidLogged = false;
                while (Environment.TickCount - start < 90000)
                {
                    try
                    {
                        uint cs;
                        if (WTSGetChildSessionId(out cs) && cs != 0 && (int)cs != mySid)
                        {
                            if (!sidLogged) { sidLogged = true; W_("f74 host guard sees child sid=" + cs + " at +" + (Environment.TickCount - start) + "ms"); }
                            var killLogged = new System.Collections.Generic.HashSet<int>();
                            uint level = 1; IntPtr pp; uint cnt;
                            if (WTSEnumerateProcessesEx(IntPtr.Zero, ref level, (int)cs, out pp, out cnt))
                            {
                                try
                                {
                                    int sz = Marshal.SizeOf(typeof(WTS_PROCESS_INFO_EX));
                                    for (int i = 0; i < (int)cnt; i++)
                                    {
                                        var info = (WTS_PROCESS_INFO_EX)Marshal.PtrToStructure(IntPtr.Add(pp, i * sz), typeof(WTS_PROCESS_INFO_EX));
                                        string nm = null;
                                        try { nm = Marshal.PtrToStringUni(info.pProcessName); } catch { }
                                        if (string.IsNullOrEmpty(nm) || !string.Equals(nm, "CrossDeviceResume.exe", StringComparison.OrdinalIgnoreCase)) continue;
                                        int pid = info.ProcessId;
                                        int age = -1;
                                        bool firstLog = killLogged.Add(pid);
                                        try
                                        {
                                            using (var p = Process.GetProcessById(pid))
                                            {
                                                if (firstLog) { try { age = (int)(DateTime.Now - p.StartTime).TotalMilliseconds; } catch { } }
                                                if (!p.HasExited)
                                                {
                                                    p.Kill();
                                                    try { p.WaitForExit(20); } catch { }
                                                }
                                            }
                                        }
                                        catch { }
                                        if (firstLog)
                                        {
                                            killed++;
                                            W_("f74 host guard pre-kill CrossDeviceResume pid=" + pid + " sid=" + cs + " age=" + age + "ms (killed=" + killed + ")");
                                        }
                                    }
                                }
                                finally { try { WTSFreeMemory(pp); } catch { } }
                            }
                            // guestkey 已启动后再守一段就退出，别一直轮询
                            if (Environment.TickCount - start > 5000 && (killed > 0 || Environment.TickCount - start > 10000))
                            {
                                try
                                {
                                    string mk = Path.Combine(Dir, "guestkey.runtime." + cs);
                                    if (File.Exists(mk) && Environment.TickCount - start > (killed > 0 ? 12000 : 10000)) break;
                                }
                                catch { }
                            }
                        }
                        else if (Environment.TickCount - start > 10000 && !sidLogged)
                        {
                            sidLogged = true;
                            W_("f74 host guard: no child sid after 10s, stop waiting");
                        }
                    }
                    catch { }
                    Thread.Sleep(15);
                }
                earlyGuardRunning = false;
            });
            t.IsBackground = true;
            t.Name = "host-crossdevice-guard";
            t.Start();
            W_("f74 host guard started");
        }
        catch (Exception e) { earlyGuardRunning = false; W_("f74 host guard start failed " + e.GetType().Name + " " + e.Message); }
    }

    static void ApplyAdvanced(object adv)
    {
        SA(adv, "AuthenticationLevel", 0);
        SA(adv, "EnableCredSspSupport", true);
        SA(adv, "ClearTextPassword", Pwd);

        // ---- 输入：让系统键真正进到子会话 ----
        SA(adv, "EnableWindowsKey", true);        // Win 键（含 Win+D / Win+R）送进子会话
        SA(adv, "AcceleratorPassthrough", true);  // 快捷键透传，不被宿主吞掉
        SA(adv, "allowBackgroundInput", false);   // 只在大窗聚焦时收键；点回本机桌面键盘立即归本机
        // f31 fix: GrabFocusOnConnect=True made MsTscAx steal the system
        // FOREGROUND the instant the RDP connection was established (internal
        // AttachThreadInput/SetForegroundWindow-style machinery inside the
        // ActiveX). Every "open virtual desktop" spawns the host and connects
        // once, so every open reordered external windows' z-order / foreground
        // MRU -- after closing the settings dialog all taskbar apps piled on
        // top of DSH. Log evidence (f31): zero "focus loss release" lines in
        // the whole session, so the f29 synthetic-key theory was disproved and
        // this property is the real culprit; timing matches perfectly
        // (spawn -> adv dump GrabFocusOnConnect=True -> Connect accepted ->
        // 2s later the user sees the wrong stacking). The host never needs the
        // grab: the mini is WS_EX_NOACTIVATE view-only (keyboard forwarding
        // runs through the guestkey pipe, mouse needs no focus), and the big
        // window focuses RDP only via click (FocusRdpFromMouse) /
        // form.Activated. The property also stays False for OCX auto-
        // reconnects, so no reconnect can grab focus either.
        SA(adv, "GrabFocusOnConnect", false);
        SA(adv, "EnableMouse", true);
        SA(adv, "SmoothScroll", true);
        SA(adv, "RelativeMouseMode", false);
        SA(adv, "DisableRdpdr", false);

        // ---- 画面/流畅度 ----
        SA(adv, "SmartSizing", SmartSize);
        SA(adv, "EnableAutoReconnect", true);
        SA(adv, "ConnectionBarShowPinButton", false);
        SA(adv, "DisplayConnectionBar", false);
        SA(adv, "RedirectClipboard", true);   // 父子会话共用剪贴板
        SA(adv, "RedirectPrinters", false);
        SA(adv, "RedirectDrives", false);
        SA(adv, "AudioRedirectionMode", 0);
        SA(adv, "BitmapPersistence", 1);
        SA(adv, "keepAliveInterval", 60000);

        // 画质档：high=全开特效；balanced=关壁纸渐变；smooth=再关动画/主题，最大化响应
        if (Quality == "smooth")
        {
            SA(adv, "NetworkConnectionType", 6);
            SA(adv, "BandwidthDetection", false);
            SA(adv, "PerformanceFlags", 0x0F);      // 关壁纸/全窗口拖拽/菜单动画/主题
            SA(adv, "Compress", 0);
            SA(adv, "CachePersistenceActive", true);
        }
        else if (Quality == "balanced")
        {
            SA(adv, "NetworkConnectionType", 6);
            SA(adv, "BandwidthDetection", false);
            SA(adv, "PerformanceFlags", 0x01);      // 只关壁纸
            SA(adv, "Compress", 0);
            SA(adv, "CachePersistenceActive", true);
        }
        else
        {
            SA(adv, "NetworkConnectionType", 6);    // LAN：不做带宽降质
            SA(adv, "BandwidthDetection", false);
            SA(adv, "PerformanceFlags", 0);         // 特效全开
            SA(adv, "Compress", 0);                 // 回环不走压缩，省 CPU
            SA(adv, "CachePersistenceActive", true);
        }

        // f71：DPI 缩放已改到 IMsRdpExtendedSettings.DesktopScaleFactor/DeviceScaleFactor（Connect 前），
        // 原 AdvancedSettings9.DesktopScaleFactor 属性不存在，已移除。
    }

    // f52/B1：连接后一次性把 ax 的每个子窗口 class+rect 打进日志，判断鼠标实际落在哪个子窗口。
    static bool dumpedChildren;
    static void DumpAxChildren()
    {
        try
        {
            if (ax == null || !ax.IsHandleCreated) { W_("B diag: dump skipped (ax not ready)"); return; }
            int n = 0;
            EnumChildWindows(ax.Handle, (ch, l) =>
            {
                var sb = new StringBuilder(128);
                GetClassName(ch, sb, 128);
                RECT r; GetWindowRect(ch, out r);
                W_("B diag: child class=" + sb.ToString() + " rect=" + (r.R - r.L) + "x" + (r.B - r.T) + " @(" + r.L + "," + r.T + ")");
                n++;
                return true;
            }, IntPtr.Zero);
            W_("B diag: ax children dumped n=" + n);
        }
        catch (Exception e) { W_("B diag: dump failed " + e.Message); }
    }

    static void Poll()
    {
        if (switching) return;   // f66：切换准备期不做任何轮询/自愈（见 switching 注释）
        EnsureOwner();
        // f75：每 200ms 兜底把活动区同步到 DSH 真实客户区（1ms follow 定时器在设置停靠/
        // 动画期会早退，这个兜底保证窗口尺寸变化后活动区永远不会停在旧宽高）。
        if (Mode == "mini" && AreaBaseSet && !animating && !ownerGoneHidden && !settingsHidden)
            RefreshAreaFromBase();
        OwnerExitWatchdog();   // f30 fix 2: self-exit when DSH is really gone
        CheckUi();
        // f41/功能C（T04）：自动化命令轮询。刻意放在 CheckUi() 之后、显示判定之前：
        // 一轮最多一次管道连接（<=250ms）就返回，绝不参与上面的 hide/park 逻辑，
        // 也不会把 SyncSuspend/SyncVisibility 的语义改掉（f27~f40 行为不变）。
        ProcessAutomationCmd();
        if (Mode == "big" && form != null && form.IsHandleCreated)
            ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
        if (form != null && form.IsHandleCreated)
        {
            IntPtr fg = GetForegroundWindow();
            // f27 fix 2: periodic safety net. Drop latched modifiers whenever the
            // big-window input grab is not fully active: focus left, pipe down,
            // suspended, or no longer in big mode. A stale ALTUP write is harmless.
            bool grabActive = Mode == "big" && Visible && !suspended && guestAlive
                              && (fg == form.Handle || fg == IntPtr.Zero);
            if (!grabActive) ReleaseHeldKeys();
        }
        int state = -1;
        try { state = Convert.ToInt32(ocx.GetType().InvokeMember("Connected", System.Reflection.BindingFlags.GetProperty, null, ocx, null)); } catch { }
        if (state == 1 && RdpState != 1)
        {
            rdpOneSince = DateTime.Now; // f34 fix 2: 连接建立时刻（抖动重置）
            childDpiLogged = false;     // f72：每次重连后重新核对子会话真实 DPI
            // f60/点图标：连接建立（含用户重登子会话）→ 排队一次快捷方式修正。
            // 真正入队要等 PING 确认管道活着（见 InstallKeyHook 的 ping.Tick），
            // 避免刚连上时 guestkey 尚未起来、命令写进黑洞后丢失。
            edgeShortcutFixPending = true;
        }
        RdpState = state; // f34 fix: 供 RestoreFromSettings 恢复门判定 RDP 就绪状态
        // f72：子会话 guestkey 上报真实 DPI（guestkey.dpi.<sid>，启动后数秒出现），
        // 与宿主期望百分比核对一次并落日志：OK 1:1 = 图标网格和真实桌面一致。
        if (state == 1 && !childDpiLogged)
        {
            try
            {
                uint cs;
                if (WTSGetChildSessionId(out cs))
                {
                    string dp = Path.Combine(Dir, "guestkey.dpi." + cs);
                    if (File.Exists(dp))
                    {
                        childDpiLogged = true;
                        string txt = File.ReadAllText(dp, Encoding.UTF8).Trim();
                        bool match = txt.StartsWith("pct=" + hostDpiPct + " ", StringComparison.Ordinal);
                        W_("child session dpi: " + txt + " (host pct=" + hostDpiPct + ") " + (match ? "OK 1:1" : "MISMATCH"));
                    }
                }
            }
            catch { }
        }
        // f52/B1：连接建立后一次性 dump ax 的全部子窗口(class+rect)，确认鼠标真正落在哪个子窗口上。
        if (state == 1 && !dumpedChildren) { dumpedChildren = true; DumpAxChildren(); }
        string s = "state=" + state;
        if (s != LastState)
        {
            LastState = s;
            W_(s + " ext=" + SafeGet(ocx, "ExtendedDisconnectReason"));
            if (state == 1)
            {
                uint child = 0;
                bool ok = WTSGetChildSessionId(out child);
                W_("childSession=" + (ok ? child.ToString() : "n/a(" + Marshal.GetLastWin32Error() + ")"));
                // f40: 标题固定 Title 常量（现为 "DeepSeek Harness"），不再拼 · 已连接 #2
                if (form.Text != Title) form.Text = Title;
                if (Mode == "mini") ApplyMiniRegion(form.Width, form.Height);
            }
        }
        Status(state == 1, state, state == 1 ? "connected" : (state == 2 ? "connecting" : "disconnected"));
        SyncSuspend();
        SyncVisibility();
        if (Mode == "mini" && Visible && overlay != null && overlay.Visible) overlay.Follow();
        // f54：光标覆盖层几何跟随（客户区/位置没变时零开销，不重画）
        FollowCursorLayer();
    }

    /// <summary>
    /// f24/§16: settings dialog and mini are mutually exclusive.
    /// Any dialog open => park the mini off-screen (dialog closed => restore).
    /// Big window keeps its original "suspend" (move away) behaviour.
    /// </summary>
    static void SyncSuspend()
    {
        try
        {
            // f41-fix: while the owner-gone hide is latched the host must stay
            // invisible. This sync can (re)show the window on its "settings closed"
            // path, which would undo the instant hide for the last frames of the
            // debounce. Nothing else needs syncing in those <=4s.
            if (ownerGoneHidden) return;
            bool wantSuspend = File.Exists(SuspendFlag);
            // f41/功能B（页面归属，第四隐藏源）：设置互斥（SuspendFlag）与「不在对话页」
            // （PageFlag）叠加成同一个「小屏该 park」意图 —— 两者走同一条
            // settingsHidden -> ParkForSettings(true) -> RestoreFromSettings() 路径，
            // 恢复语义（settingsHiddenRect 记录的回来位置、只在真正显示时归位、
            // 关设置首帧不闪）全部原样复用，没有任何新状态机。
            // 叠加语义：任一源为 on -> park；两源都清零 -> 恢复。
            // 只作用于 mini 分支：大窗分支仍只看 wantSuspend，页面归属不约束大窗
            // （避免 §16.8 D2 那一类冷启动/大窗回归）。
            bool wantParkMini = wantSuspend || File.Exists(PageFlag);
            SettingsCut = ReadSettingsPanel();
            if (SettingsCut != lastLoggedCut)
            {
                lastLoggedCut = SettingsCut;
                W_("sync cut=" + SettingsCut + " exists=" + File.Exists(PanelPath) + " mode=" + Mode + " prepared=" + PreparedHidden + " anim=" + animating + " susp=" + suspended + " pageAway=" + (wantParkMini && !wantSuspend));
            }

            if (Mode == "mini")
            {
                // f64：mini 不走大窗的挂起态。若从 big（设置开着）经缩回/动画切到
                // mini，suspended 可能残留在 true，而 big 分支此后永远轮不到，它就
                // 再也不会被清掉——/show、RestoreFromSettings、FollowOwnerMove 全部
                // 被这一个陈旧布尔挡死（用户看到的「绿点永远点不动、小屏永远不出来」）。
                if (suspended) { suspended = false; W_("clear stale suspended in mini"); }
                if (animating) return;
                if (wantParkMini)
                {
                    // User gave up the "hole in the mini" approach (§5.1 white
                    // cut). No more Region cutting: hide the whole mini while
                    // any settings dialog is open, using the RDP-safe park.
                    if (!settingsHidden)
                    {
                        settingsHidden = true;
                        if (suspended) suspended = false; // mini no longer uses the big-window suspend path
                        ParkForSettings(true);
                        W_("mini hidden by " + (wantSuspend ? "settings dialog" : "page leave"));
                    }
                    return;
                }
                if (settingsHidden)
                {
                    RestoreFromSettings();
                    return;
                }
                if (settingsPeek != null) DismissSettingsPeek(false);
                ApplyMiniRegion(form.Width, form.Height);
                if (Visible && !ownerAutoHidden && !PreparedHidden &&
                    (overlay == null || overlay.IsDisposed || !overlay.Visible)) EnsureOverlay();
                return;
            }

            // f41/功能B: big window keeps the ORIGINAL behaviour -- page ownership
            // only governs the mini (wantParkMini is deliberately not used here).
            // f52：与 mini 对称——动画期不同步 suspend（动画会把 Opacity 压到 0，无视觉后果，不阻断）。
            if (animating) return;
            if (wantSuspend)
            {
                bool changed = !suspended;
                suspended = true;
                if (changed) CancelAnimation();
                if (changed && form.IsHandleCreated) SuspendRect = form.Bounds;
                // f52/A6：冷启动(big+设置开着)时窗口可能已被 Shown/EnterBig 的旧 SW_HIDE 藏掉，
                // 原来只看 IsWindowVisible 会把这条纠正路挡死。补 (Visible && !bigOwnerHidden)
                // 让「本该可见」的大窗即便当前被藏也进来做一次可见/不透明兜底。
                if (form.IsHandleCreated && (IsWindowVisible(form.Handle) || (Visible && !bigOwnerHidden)))
                {
                    // f57/问题3（用户最新澄清）：「打开设置这个在任务栏可见，但是打不打开设置这个
                    // 窗口模式他依旧是这种状态」——大窗的 z 序/位置/任务栏状态必须与「设置没开」
                    // 时**完全一样**。所以这里既不做 f56 的「压到 DSH 之后」，也不做 f53 的
                    // 「抬到 DSH 之上」，更不 SW_HIDE；只保留与 z 序无关的可见性/不透明兜底。
                    if (PreparedHidden) ParkPrepared();
                    // f52/A6：启动段 form.Opacity=0.01 是无条件设的；big+设置开着重启宿主这条路径
                    // 没人复位 Opacity（不走 RestorePrepared / EnterBig 的 parked 复位），必须在此复位，
                    // 否则大窗 RDP 不断连了但停在 1% 不透明度——用户看不见窗口（原症状换形式复现）。
                    else { if (form.Opacity < 0.9) form.Opacity = 1; EnsureBigVisibleInSettings(); }
                    HideOverlay();
                }
                if (changed) W_("big suspended by ui (visible, z-order untouched) opacity=" + form.Opacity);
                return;
            }
            if (!suspended) return;
            suspended = false;
            if (!form.IsHandleCreated) return;
            if (Visible)
            {
                // f52/问题A：big 模式打开设置时窗口从未离开原位（也不压序），关设置时
                // 无需再按 SuspendRect 摆位置（那是旧 SW_HIDE 方案的还原动作）。
                // f57/问题3：关设置**不抬 z 序**（f56 的 RaiseBig(false) 已删除）——
                // 大窗在「设置开着 / 没开」两种状态下的层级必须一模一样，见 §29。
                if (Mode != "big" && SuspendRect.Width > 100)
                    SetWindowPos(form.Handle, IntPtr.Zero, SuspendRect.X, SuspendRect.Y, SuspendRect.Width, SuspendRect.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                if (Mode == "mini")
                {
                    if (ownerAutoHidden) { W_("resumed by ui (owner hidden)"); return; }
                    ShowWindow(form.Handle, SW_SHOWNOACTIVATE); EnsureOverlay(); RaiseMini();
                }
                else
                {
                    // f57：关设置也**不抬 z 序、不抢焦点**。f56 这里的 RaiseBig(false) 会把本来
                    // 位于 DSH 之后的大窗拉到最前，导致「开设置 / 关设置」两种状态 z 序不一样，
                    // 正是用户这次要消除的现象。只做 1% 幽灵复位 + 必要时的可见性兜底。
                    form.Opacity = 1;
                    if (Visible && !IsWindowVisible(form.Handle)) ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
                    // FocusRdp() 自带「前台不是大窗就直接 return」守卫 —— 不激活、不改 z 序，
                    // 只在大窗本来就是前台时把键盘焦点交回 RDP 控件（Win 键等仍进子会话）。
                    FocusRdp();
                }
                W_("resumed by ui");
            }
        }
        catch (Exception e) { W_("suspend failed " + e.Message); }
    }

    static Rectangle ReadSettingsPanel()
    {
        try
        {
            if (!File.Exists(PanelPath)) return Rectangle.Empty;
            string s = File.ReadAllText(PanelPath);
            int x = 0, y = 0, w = 0, h = 0;
            Match m = Regex.Match(s, "\"x\"\\s*:\\s*(-?\\d+)");
            if (m.Success) x = int.Parse(m.Groups[1].Value);
            m = Regex.Match(s, "\"y\"\\s*:\\s*(-?\\d+)");
            if (m.Success) y = int.Parse(m.Groups[1].Value);
            m = Regex.Match(s, "\"w\"\\s*:\\s*(-?\\d+)");
            if (m.Success) w = int.Parse(m.Groups[1].Value);
            m = Regex.Match(s, "\"h\"\\s*:\\s*(-?\\d+)");
            if (m.Success) h = int.Parse(m.Groups[1].Value);
            if (w < 120 || h < 100) return Rectangle.Empty;
            // f23/bug1: Chromium's window.screenX/screenY lag the real window during
            // a drag, so absolute panel rects from the page land at the wrong screen
            // position and the region hole is cut beside (not under) the settings
            // card — visually a hard white "stuck" edge. The page now reports the
            // card in CLIENT-relative coords (rel=1); convert with the owner's REAL
            // client origin so the hole tracks the card exactly. Old absolute
            // files without rel keep working unchanged.
            int rel = 0;
            m = Regex.Match(s, "\"rel\"\\s*:\\s*(-?\\d+)");
            if (m.Success) rel = int.Parse(m.Groups[1].Value);
            if (rel == 1)
            {
                if (dshOwner == IntPtr.Zero || !IsWindow(dshOwner)) return Rectangle.Empty;
                var p = new POINT { X = 0, Y = 0 };
                if (!ClientToScreen(dshOwner, ref p)) return Rectangle.Empty;
                return new Rectangle(p.X + x, p.Y + y, w, h);
            }
            return new Rectangle(x, y, w, h);
        }
        catch { return Rectangle.Empty; }
    }

    /// <summary>按 hidden.flag 显隐窗口；只隐藏，不退出、不断开会话。</summary>
    static void SyncVisibility()
    {
        try
        {
            bool wantHidden = File.Exists(HideFlag);
            if (wantHidden == !Visible) return;
            if (!form.IsHandleCreated) return;
            // f41-fix: DSH is gone and the host is visually hidden for the rest of
            // the 4s debounce. A /show command arriving now must NOT re-materialise
            // the window (the dot may still be on screen for a poll or two); the
            // armed state always wins until it resolves into restore or exit.
            if (ownerGoneHidden) return;
            if (wantHidden)
            {
                CancelAnimation();
                if (settingsPeek != null) DismissSettingsPeek(false);
                if (PreparedHidden)
                {
                    Visible = false;
                    ParkPrepared();
                    W_("prepared hidden");
                    return;
                }
                // f24: the mini is already parked off-screen while the settings
                // dialog is open. Never SW_HIDE an RDP host window.
                if (settingsHidden)
                {
                    Visible = false;
                    HideOverlay();
                    W_("hidden by dot (settings open, parked)");
                    return;
                }
                ShowWindow(form.Handle, SW_HIDE);
                HideOverlay();
                Visible = false;
                W_("hidden by dot");
            }
            else
            {
                if (PreparedHidden)
                {
                    RestorePrepared();
                    // f24: /show arrives BEFORE the dialog closes (the user first
                    // clicks "open virtual desktop" in settings). RestorePrepared
                    // reveals the mini, so immediately park it again within this
                    // same call — no frame is pumped in between, no flash.
                    // Check the flag directly too: /show can beat the first
                    // SyncSuspend poll after a fresh host start.
                    bool alreadySettingsHidden = settingsHidden;
                    // f41/功能B: PageFlag joins this gate too -- a /show that lands
                    // while we are away from the conversation page must not
                    // re-materialise the mini on top of the plugin page.
                    if (alreadySettingsHidden || File.Exists(SuspendFlag) || File.Exists(PageFlag))
                    {
                        settingsHidden = true;
                        ParkForSettings(!alreadySettingsHidden);
                    }
                    W_("prepared shown mode=" + Mode + " settingsHidden=" + settingsHidden);
                    return;
                }
                // f34 fix: f33 QA 遗留观察 1。旧顺序是先 Visible=true 再查
                // settingsHidden / suspended.flag：若「小屏已揭示(Opacity=1)→圆点
                // SW_HIDE→suspended.flag 刚写入→/show 在首次 SyncSuspend 轮询(≈40ms)
                // 前到达」，Visible=true 会把刚被 SW_HIDE 的窗口以 100% 不透明重新
                // ShowWindow 到在屏的小屏位，下一句 ParkForSettings 才挪屏外 ——
                // DWM 异步合成（vsync 驱动，不等应用泵消息）正好抓到这帧「在屏+100%」。
                // 与 f33 同款手法：先读 flag 文件，命中就直接停到 ParkForSettings
                // 停靠态（屏外 -4000 + 1%），Visible=true 只是同步 WinForms 标志，
                // 期间窗口不可见。ownerAutoHidden 优先级保持原样（owner 隐藏路径
                // 依旧先返回，不被本轮改动触碰）。
                bool miniSettingsPark = Mode == "mini" && !ownerAutoHidden &&
                    (settingsHidden || File.Exists(SuspendFlag) || File.Exists(PageFlag));
                if (miniSettingsPark)
                {
                    bool alreadySettingsHidden = settingsHidden;
                    settingsHidden = true;
                    ParkForSettings(!alreadySettingsHidden);
                    Visible = true;
                    W_("shown by dot (settings open, parked)");
                    return;
                }
                Visible = true;
                if (suspended) { W_("shown by dot (still suspended)"); return; }
                if (Mode == "mini")
                {
                    if (ownerAutoHidden) { W_("shown by dot (owner hidden)"); return; }
                    // f24: no hole cutting any more. SyncSuspend keeps the mini
                    // parked until the dialog closes; only show it when clear.
                    ShowMiniWindow();
                }
                else
                {
                    form.Opacity = 1;
                    RaiseBig();
                }
                RaiseMini();
                W_("shown by dot mode=" + Mode);
            }
        }
        catch (Exception e) { W_("visibility failed " + e.Message); }
    }

    // f64：自愈看门狗（follow 定时器里每帧调用，内部按 300ms 节流）。
    // 覆盖所有「本该显示却不在屏上」的早退/寄存死路：SyncVisibility 的 parked 分支、
    // RestoreFromSettings 的 return、动画收尾被设置面板打断……只要宿主进程还活着、
    // 用户要显示、没有设置/挂起/页面归属/owner 隐藏，就让小屏回到该在的位置。
    static void MiniShowWatchdog()
    {
        try
        {
            if (Mode != "mini" || animating || !bootReady) return;
            int now = Environment.TickCount;
            if (now - lastMiniWatchTick < 300) return;
            lastMiniWatchTick = now;
            if (form == null || !form.IsHandleCreated) return;
            if (!Visible || PreparedHidden || suspended || ownerAutoHidden || ownerGoneHidden) return;
            if (settingsHidden || File.Exists(SuspendFlag) || File.Exists(PageFlag)) return;
            if (File.Exists(HideFlag)) return;
            // 首显揭示还在计时（窗口停在 0.01 等 RDP 画出首帧）时不算卡死，别打断它。
            if (revealTimer != null && revealTimer.Enabled) return;
            // 停在 (-4000,-4000) 的停靠位不算在屏。
            if (IsMiniOnScreen()) return;
            W_("watchdog: mini off-screen while should-show (settingsHidden=" + settingsHidden +
               " ownerAuto=" + ownerAutoHidden + " bounds=" + form.Bounds + ") -> ShowMiniWindow");
            ShowMiniWindow();
            RaiseMini();
        }
        catch (Exception e) { W_("mini watchdog failed " + e.Message); }
    }

    static bool IsMiniOnScreen()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return false;
            if (!IsWindowVisible(form.Handle)) return false;
            RECT r;
            if (!GetWindowRect(form.Handle, out r)) return false;
            if (r.L <= -1000 || r.T <= -1000) return false;
            if (form.Opacity < 0.5) return false;
            return r.R - r.L > 40 && r.B - r.T > 40;
        }
        catch { return false; }
    }

    static void ParkPrepared()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            // 不能用 Opacity=0 或挪出屏幕：RDP ActiveX 会认为宿主不可见，连接一直停在 state=2 然后超时。
            // 用 1% 不透明度留在小屏位置，视觉上基本看不见，但窗口仍是 visible + on-screen。
            form.Opacity = 0.01;
            form.ShowInTaskbar = false;
            HideOverlay();
        }
        catch { }
    }

    static void RestorePrepared()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) { PreparedHidden = false; StartHidden = false; Visible = true; return; }
            PreparedHidden = false;
            StartHidden = false;
            // f33 fix: 设置面板开着时（suspended.flag 存在 / settingsHidden）整条
            // 恢复链必须保持 1% 遮黑，绝不出现 100% 不透明的在屏帧。旧代码无条件
            // Opacity=1 再走 ShowMiniWindow，靠调用方 SyncVisibility 的 /show 分支
            // 紧接着 ParkForSettings 兜底；f32 改 1% 遮黑后，「已显示 + 全不透明」
            // 的竞态帧（DWM 按 vsync 异步合成，不等应用泵消息）就是用户看到的
            // “闪一下，打开了然后突然消失”。现在设置开着时停在 0.01、跳过整个
            // 揭示流程，由 SyncVisibility 的 ParkForSettings 挪到 (-4000) 屏外
            // 停靠；ax 保持 parked，关设置时 RestoreFromSettings 会
            // RestoreRdpSurface + 置 miniReady + Opacity=1（f24/S2、f24/D1
            // 恢复链原样，未被本守卫破坏）。
            bool settingsParkNow = Mode == "mini" && (settingsHidden || File.Exists(SuspendFlag) || File.Exists(PageFlag));
            Visible = true;
            // f34 fix: 快速叉设置路径的第二处竞态帧。旧代码 settingsParkNow=false 时
            // 无条件 Opacity=1 —— 该路径里窗口可能还停在 ParkPrepared 的小屏原位
            // （在屏、ax 未 park、RDP 连接中未画首帧，控件底是浅灰），DWM 异步合成
            // 会在「这里置 1」与「ShowMiniWindow 首显分支补 0.01」之间抓到一帧
            // 100% 灰窗（用户看到的“闪一下”形态之一）。mini 的不透明度一律交给
            // ShowMiniWindow 自管（首显 0.01 + StartMiniReveal 揭示；非首显它自己
            // 置 1，见 L2203 同一调用链），这里只保留 big 模式的置 1 和 mini 停靠/
            // 未就绪时的 0.01 遮黑。
            if (Mode != "mini") form.Opacity = 1;
            else if (settingsParkNow || !miniReady) form.Opacity = 0.01;
            form.ShowInTaskbar = (Mode != "mini");
            if (Mode == "mini")
            {
                ApplyMiniBounds();
                SettingsCut = ReadSettingsPanel();
                ApplyMiniRegion(form.Width, form.Height);
                if (settingsParkNow)
                {
                    settingsHidden = true;
                    W_("prepared shown parked (settings open)");
                }
                else
                {
                    ShowMiniWindow();
                    RaiseMini();
                }
            }
            else
            {
                form.ShowInTaskbar = true;
                RaiseBig();
            }
        }
        catch { }
    }

    /// <summary>
    /// f24/§16: park the mini off-screen while a settings dialog is open.
    /// The window stays SHOWN — SW_HIDE would make the RDP ActiveX host think it
    /// is invisible and drop the session after ~15s. Same trick as
    /// PreparedHidden / bigOwnerHidden: off-screen + 1% opacity + no taskbar.
    /// captureRect=true records where to come back; false keeps the recorded rect
    /// (used when re-parking after /show while the dialog is still open).
    /// </summary>
    static void ParkForSettings(bool captureRect = true)
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            if (captureRect)
            {
                settingsHiddenRect = MiniScreenBounds();
                if (settingsHiddenRect.IsEmpty || settingsHiddenRect.X < -1000) settingsHiddenRect = form.Bounds;
            }
            form.ShowInTaskbar = false;
            form.Opacity = 0.01;
            SetWindowPos(form.Handle, IntPtr.Zero, -4000, -4000, form.Width, form.Height,
                         SWP_NOZORDER | SWP_NOACTIVATE);
            // f24/D2: a parked window must still be SHOWN. The boot path hides
            // the host right after form.Show(), and settings "Apply" restarts the
            // host while the dialog is still open — without this call the RDP
            // host would stay hidden for the whole dialog lifetime, stall at
            // state=2 and drop after ~15s. At (-4000,-4000) with 1% opacity the
            // window is visually invisible while remaining "visible" to RDP.
            ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
            HideOverlay();
        }
        catch { }
    }

    /// <summary>
    /// f24/§16: bring the mini back after the settings dialog closes. Only when
    /// every OTHER hide reason (dot / PreparedHidden / owner / big suspend) has
    /// cleared does it move the HWND back on-screen and show it. If another
    /// reason is still active it stays parked off-screen (f24/S2) — the later
    /// dot/owner restore path repositions it via MiniRect.
    /// </summary>
    static void RestoreFromSettings()
    {
        try
        {
            if (!settingsHidden) return;
            settingsHidden = false;
            if (Mode != "mini" || form == null || !form.IsHandleCreated) return;

            RECT nr = ReadOwnerRect();
            Rectangle want = settingsHiddenRect.Width > 100
                ? settingsHiddenRect
                : new Rectangle(MiniArea.Right - MiniW - 12, MiniArea.Bottom - MiniH - 12, MiniW, MiniH);
            // DSH may have been dragged while the dialog was open. Re-base from
            // the SAME absolute owner+offset used by FollowOwnerMove (f23), so
            // the mini comes back where it belongs instead of a stale spot.
            if (miniOffsetSet && nr.R != 0 && nr.B != 0)
                want = new Rectangle(nr.L + miniOwnerOffset.X, nr.T + miniOwnerOffset.Y, form.Width, form.Height);
            if (AreaBaseSet) RefreshAreaFromBase();
            MiniRect = ClampMini(want);
            lastOwnerRect = nr;

            // f24/S2: only move the HWND back on-screen when we are really going
            // to show it. Otherwise a 1%-opacity window sitting at the mini spot
            // is an invisible click-eater over DSH (LWA_ALPHA does not make it
            // click-through). Keep it parked off-screen; the later dot/owner
            // restore path repositions it (ShowMiniWindow / RestoreMiniForOwner).
            // f64：旧代码在这里静默 return，只要 Visible / ownerAutoHidden / suspended
            // 任一为假就永远不恢复（而 settingsHidden 已被上面清成 false，下一轮
            // SyncSuspend 不会再调本函数）——小屏就此永久钉在屏外，绿点常绿。
            // 现在：mini 里陈旧的 suspended 直接清掉；确实不该显示（用户主动隐藏 /
            // DSH 最小化）时保持停靠，但留下日志，交给 /show 或 RestoreMiniForOwner 恢复。
            if (suspended) { suspended = false; W_("clear stale suspended in restore"); }
            if (!Visible || PreparedHidden || ownerAutoHidden)
            {
                W_("settings closed: still parked visible=" + Visible + " prepared=" + PreparedHidden +
                   " ownerAuto=" + ownerAutoHidden);
                return;
            }
            SetWindowPos(form.Handle, IntPtr.Zero, MiniRect.X, MiniRect.Y, MiniRect.Width, MiniRect.Height,
                         SWP_NOZORDER | SWP_NOACTIVATE);

            // f34 fix: 问题一主根因 —— f33 的「画好才揭」只覆盖了 ShowMiniWindow
            // 首显分支（StartMiniReveal），没有覆盖 RestoreFromSettings。快速叉设置
            // 时序（逐行实证）：spawn(--hidden, PreparedHidden, ParkPrepared 在屏
            // 0.01) → 首次 SyncSuspend 轮询 want=true → settingsHidden=true +
            // ParkForSettings(-4000) → 用户瞬间关设置（flag 删除）→ /show 先到：
            // RestorePrepared 置 PreparedHidden=false 且 settingsParkNow=true 只是
            // 再停靠 → 下一次轮询 want=false → RestoreFromSettings 真正恢复，此时
            // RDP 刚连上/首帧未画（boot L554 已把 ax park 到客户区外，控件底浅灰），
            // 旧代码无条件
            // Opacity=1 + ShowWindow + RestoreRdpSurface 把灰底直接抬上屏 —— 用户
            // 看到的“DSH 对话界面之后突然闪一下的一帧灰窗”。慢速路径不闪是因为
            // 轮到 RestoreFromSettings 时桌面早已画好。未就绪则保持
            // 1% 遮黑、窗口已就位（MiniRect），交给 StartMiniReveal 按 f33 原语义
            // 揭示（≥1.2s 时间门 + tick50 超时才 Opacity=1 + RestoreRdpSurface +
            // RaiseMini，RestoreRdpSurface 由 TickMiniReveal 统一执行，f24/S3 链
            // 不变）；miniReady=true（此前已揭示过）的常规关闭路径仍是立即恢复，
            // 不受影响。就绪判据的机制修正见下方 f34 fix 2 注释。
            // f34 fix 2 (QA 复核单)：上面的初版门用 PrintWindow(form)+LooksBlank
            // 做「非空画面」判据，在叉设置场景机制性失效 —— boot L554
            // `if (!miniReady) ParkRdpSurface()` 把 ax 挪到客户区外，PrintWindow
            // (form) 只能拍到 form 背景（bootMini 时 246,246,248 浅灰，L469），
            // LooksBlank 只识别近黑 → 浅灰全亮 → frameReady 恒真，门退化为纯
            // RdpState 门。抓 ax.Handle 同样无效：pre-first-frame 的 ax 缓冲内容
            // 就是控件灰底，LooksBlank 无法区分「灰底未画」与「已画首帧」，还引入
            // PrintWindow(ax) 对 DComp 恒黑导致慢速路径退化 1.2s 的对称风险。
            // 像素探针在本场景原理上无法区分两种状态，改为确定性判据：
            //   miniReady（此前已揭示过，内容必然画过）或
            //   RdpState==1 且 Connected 持续 ≥600ms（localhost 首帧 <200ms 到达，
            //   600ms 覆盖首帧窗口且不误伤慢速路径——用户等 2~3s 后关闭时 age
            //   必然远超 600ms，保持零延迟）。
            // 未达标则保持 1% 遮黑、窗口已就位（MiniRect），交给 StartMiniReveal
            // 按 f33 原语义揭示（≥1.2s 时间门 + tick50 超时，TickMiniReveal 的
            // 揭示链含 RestoreRdpSurface，f24/S3 不变，原函数一行未改）。
            bool rdpStable = RdpState == 1 &&
                (DateTime.Now - rdpOneSince).TotalMilliseconds >= 600;
            if (!miniReady && !rdpStable)
            {
                form.Opacity = 0.01;
                form.ShowInTaskbar = false;
                ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
                StartMiniReveal();
                // f34 fix 2: gated 日志可直接判读门在等什么（确定性判据，无像素
                // 判据"恒真"问题）：reason=connect（RDP 未连上，等连接）/
                // reason=age（已连上但 <600ms，等首帧稳定窗口）。判读规则：
                // TickMiniReveal 的 ticks 在 ax parked 态恒为 12（blank 探针拍到
                // 浅灰 form 底恒"非空"，即 QA 复核单证实的恒真），ticks>12 才
                // 表示真在等 RDP 画面（非 parked 态才会出现）。
                W_("mini restore gated reason=" + (RdpState == 1 ? "age" : "connect") +
                   " rdp=" + RdpState + " ageMs=" +
                   (rdpOneSince == DateTime.MinValue ? -1 : (long)(DateTime.Now - rdpOneSince).TotalMilliseconds) +
                   " " + MiniRect);
                return;
            }

            form.Opacity = 1;
            form.ShowInTaskbar = false;
            ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
            // f24/D1: the host may have cold-started straight into the parked
            // state (settings "Apply" restarts it), so ShowMiniWindow never ran
            // the first-reveal gate and miniReady is still false. Mark it ready
            // here, otherwise the NEXT dot show would re-enter the "first" branch
            // (ParkRdpSurface + HWND_BOTTOM + 1.2s wait) and feel unresponsive.
            miniReady = true;
            // The RDP surface may have been parked while hidden; put it back in
            // the client area before raising, otherwise the mini shows black.
            if (axParked) RestoreRdpSurface();
            SettingsCut = ReadSettingsPanel();
            ApplyMiniRegion(form.Width, form.Height);
            EnsureOverlay();
            RaiseMini();
            W_("mini shown after settings closed " + MiniRect);
        }
        catch { }
    }

    static void Status(bool ok, int state, string text)
    {
        try
        {
            uint child = 0; bool hasChild = WTSGetChildSessionId(out child);
            int rx = 0, ry = 0, rw2 = 0, rh2 = 0;
            if (form != null && form.IsHandleCreated) { rx = form.Left; ry = form.Top; rw2 = form.Width; rh2 = form.Height; }
            // f41/功能B: a mini parked because the user left the conversation page is
            // NOT visible either -- same reasoning as settingsHidden below. MINI only:
            // page ownership never parks the big window.
            bool pageAway = Mode == "mini" && File.Exists(PageFlag);
            // f41/功能A：占用锁信息（只透出，不判定）。owner.json 由服务端写，
            // 这里宽松正则取 "conv"（别用严格 JSON 反序列化，§8 约定），
            // 只保留安全字符，避免把任意文本拼进 JSON。
            string ownerConv = "";
            try
            {
                if (File.Exists(OwnerPath))
                {
                    string ownerText = File.ReadAllText(OwnerPath, Encoding.UTF8);
                    Match ownerMatch = Regex.Match(ownerText, "\"conv\"\\s*:\\s*\"([^\"]{0,80})\"");
                    if (ownerMatch.Success)
                        ownerConv = Regex.Replace(ownerMatch.Groups[1].Value, "[^A-Za-z0-9_.:-]", "");
                }
            }
            catch { }
            string json = "{\"connected\":" + (ok ? "true" : "false") + ",\"state\":" + state +
                          ",\"text\":\"" + text + "\"" +
                          ",\"build\":\"" + GuestKeyBuildTag + "\"" +
                          ",\"childSession\":" + (hasChild ? child.ToString() : "0") +
                          ",\"width\":" + W + ",\"height\":" + H +
                          ",\"quality\":\"" + Quality + "\",\"priority\":\"" + Priority + "\"" +
                          // handoff §5.3: a window hidden by owner detection is
                          // NOT visible to the user even though Visible (the
                          // user's show/hide intent) is still true. Report the
                          // real on-screen state so the dot does not stay gray.
                          // f24: settingsHidden is a MINI-only hide reason; in big
                          // mode it must not force visible=false.
                          // f41: pageAway (left the conversation page) is the same
                          // kind of MINI-only hide reason and joins the same expr.
                          ",\"visible\":" + ((Visible && !ownerAutoHidden && !bigOwnerHidden && !(Mode == "mini" && (settingsHidden || pageAway)) && IsReallyOnScreen()) ? "true" : "false") +
                          ",\"pageAway\":" + (pageAway ? "true" : "false") +
                          // f41/功能C（T04）：宿主此刻是否正在分轮投递自动化命令（只透出状态，
                          // 不参与任何隐藏/占用判定）。一轮只发一批、每批 <=300ms，命令排在
                          // 前一条后面时前端/工具能据此解释「为什么慢了半拍」。
                          ",\"busy\":" + (pendingSeq != 0 ? "true" : "false") +
                          // f41/功能A：occupied 用 ownerConv 非空来判（服务端不写空 conv）。
                          ",\"occupied\":" + (ownerConv.Length > 0 ? "true" : "false") +
                          ",\"ownerConvId\":\"" + ownerConv + "\"" +
                          ",\"mode\":\"" + Mode + "\"" +
                          ",\"rect\":{\"x\":" + rx + ",\"y\":" + ry + ",\"w\":" + rw2 + ",\"h\":" + rh2 + "}" +
                          ",\"pid\":" + Process.GetCurrentProcess().Id +
                          ",\"at\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\"}";
            File.WriteAllText(StatusPath, json, Encoding.UTF8);
        }
        catch { }
    }

    static string ExtGet(IMsRdpExtendedSettings e, string n)
    {
        try { object v = e.get_Property(n); return Convert.ToString(v); }
        catch (Exception ex) { return "err:" + ex.GetType().Name; }
    }
    static object SafeGet(object o, string n)
    {
        try { return o.GetType().InvokeMember(n, System.Reflection.BindingFlags.GetProperty, null, o, null); } catch { return "?"; }
    }
    static void Set(object o, string n, object v)
    {
        try { o.GetType().InvokeMember(n, System.Reflection.BindingFlags.SetProperty, null, o, new object[] { v }); }
        catch (Exception e) { W_("set " + n + " failed " + e.GetType().Name); }
    }
    static void SA(object o, string n, object v)
    {
        try
        {
            o.GetType().InvokeMember(n, System.Reflection.BindingFlags.SetProperty, null, o, new object[] { v });
            W_("  adv." + n + "=" + (n == "ClearTextPassword" ? "***" : Convert.ToString(v)));
        }
        catch { W_("  adv." + n + " failed"); }
    }

    static void W_(string s)
    {
        try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n", Encoding.UTF8); } catch { }
    }

    /// <summary>f52/B：供 AxRdp 等外部类写诊断日志（W_ 是 private）。</summary>
    public static void DiagLog(string s) { W_("B diag: " + s); }

    // ---------------- 小屏 / 大窗 ----------------

    static bool AreaLooksValid(Rectangle a)
    {
        if (a.Width < 240 || a.Height < 160) return false;
        if (a.X < -10000 || a.Y < -10000 || a.Width > 10000 || a.Height > 10000) return false;
        foreach (Screen s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(a)) return true;
        return false;
    }

    static Rectangle OwnerRectNow()
    {
        try
        {
            RECT r;
            if (dshOwner != IntPtr.Zero && GetWindowRect(dshOwner, out r))
                return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
        }
        catch { }
        return Rectangle.Empty;
    }

    /// <summary>f70：DSH 主窗客户区（屏幕坐标，宿主自己的坐标系）。</summary>
    static Rectangle OwnerClientRectNow()
    {
        try
        {
            if (dshOwner == IntPtr.Zero || !IsWindow(dshOwner)) return Rectangle.Empty;
            RECT cr;
            POINT origin = new POINT { X = 0, Y = 0 };
            if (!GetClientRect(dshOwner, out cr) || !ClientToScreen(dshOwner, ref origin)) return Rectangle.Empty;
            int cw = cr.R - cr.L, ch = cr.B - cr.T;
            if (cw < 240 || ch < 160) return Rectangle.Empty;
            return new Rectangle(origin.X, origin.Y, cw, ch);
        }
        catch { return Rectangle.Empty; }
    }

    // f70：把前端 area 归一化到宿主坐标系。
    // 根因（150% 机器逐帧实测）：前端 area 的语义一直是「整个窗口视口：宽=视口宽，
    // 高=视口高-顶栏」，但高 DPI 机上前端拿到的 CSS 像素视口只有 1200×772，而宿主
    // 的 DSH 主窗是 1921×1232（约 1/1.6）。宿主把 1200×772 当物理坐标和主窗求交，
    // 活动区被裁成 1184×772 —— 只有窗口左上角 61.6%，小屏拖到那块边界就拖不动。
    // 宿主自己点得出真实客户区，所以尺寸只要明显对不上（<90% 或 >115%），就用
    // 「真实客户区 - 顶栏(按前端上报的占比，缩放无关)」重建活动区。100% 机器比例
    // ≈1 时完全不改，保持前端上报值。
    static int ClampAreaTopPx(int top, Rectangle c)
    {
        int maxTop = Math.Max(0, c.Height - 160);
        if (top < 0) top = 0;
        if (top > maxTop) top = maxTop;
        return top;
    }

    static int ResolveAreaTopPx(Rectangle c)
    {
        if (c.Height <= 0) return 0;
        if (AreaTopPx >= 0) return ClampAreaTopPx(AreaTopPx, c);
        int tf = (AreaTopFrac >= 0 && AreaTopFrac <= 400) ? AreaTopFrac : 50;
        return ClampAreaTopPx((int)Math.Round(c.Height * (tf / 1000.0)), c);
    }

    // f75：report 里记下顶栏物理高度。新前端带 tf（千分比）直接换算；旧前端没有 tf 时，
    // 如果 report 宽度和真实客户区一致（100% 机器 / 未缩放），用 客户区高 - report高 反推；
    // 否则按 DSH 顶栏约 5% 兜底。
    static void NoteAreaTopFromReport(Rectangle report, int topFrac, Rectangle c)
    {
        if (c.IsEmpty) return;
        if (topFrac >= 0 && topFrac <= 400)
        {
            AreaTopFrac = topFrac;
            AreaTopPx = ClampAreaTopPx((int)Math.Round(c.Height * (topFrac / 1000.0)), c);
            return;
        }
        if (AreaTopPx >= 0) return;
        if (report.Width >= 1 && Math.Abs(report.Width - c.Width) <= Math.Max(4, c.Width / 100)
            && report.Height >= 100 && report.Height <= c.Height)
        {
            AreaTopPx = ClampAreaTopPx(c.Height - report.Height, c);
        }
        else
        {
            AreaTopPx = ClampAreaTopPx((int)Math.Round(c.Height * 0.05), c);
        }
    }

    // f75：宿主权威活动区 = 当前 DSH 真实客户区 - 顶栏物理高度。
    // 不依赖前端 CSS 视口尺寸、不依赖 resize 期间前端上报是否成功，100%/150%/175%/200% 通用。
    static Rectangle CanonicalAreaFromOwnerClient(Rectangle c)
    {
        if (c.Width < 240 || c.Height < 160) return Rectangle.Empty;
        int top = ResolveAreaTopPx(c);
        var full = new Rectangle(c.Left, c.Top + top, c.Width, c.Height - top);
        if (full.Width < 240 || full.Height < 160) return Rectangle.Empty;
        return full;
    }

    static Rectangle NormalizeAreaFromFrontend(Rectangle a, int topFrac)
    {
        if (a.Width < 1 || a.Height < 1) return a;
        var c = OwnerClientRectNow();
        if (c.IsEmpty) return a;
        NoteAreaTopFromReport(a, topFrac, c);
        int topHost = ResolveAreaTopPx(c);
        var full = new Rectangle(c.Left, c.Top + topHost, c.Width, c.Height - topHost);
        if (full.Width < 240 || full.Height < 160) return a;
        double rw = a.Width / (double)c.Width;
        double rh = a.Height / (double)Math.Max(1, c.Height - topHost);
        bool mismatch = rw < 0.90 || rh < 0.90 || rw > 1.15 || rh > 1.15;
        if (!mismatch) return a;
        int nowTick = Environment.TickCount;
        if (nowTick - lastAreaNormLogTick < 0 || nowTick - lastAreaNormLogTick >= 3000)
        {
            lastAreaNormLogTick = nowTick;
            int tfLog = (topFrac >= 0 && topFrac <= 400) ? topFrac : (AreaTopFrac >= 0 && AreaTopFrac <= 400 ? AreaTopFrac : 50);
            W_("area normalized (dpi/zoom mismatch): report=" + a + " client=" + c + " tf=" + tfLog
               + " topPx=" + topHost + " -> " + full + " ratio=" + rw.ToString("0.###") + "x" + rh.ToString("0.###"));
        }
        return full;
    }
    static int lastAreaNormLogTick;

    /// <summary>记下前端给的活动区，同时记下当时 DSH 主窗的位置。</summary>
    static void RebaseArea(Rectangle a, Rectangle owner)
    {
        if (a.IsEmpty) return;
        AreaBase = a;
        AreaBaseOwner = owner.IsEmpty ? Point.Empty : owner.Location;
        AreaBaseSet = true;
        MiniArea = a;
        if (overlay != null) overlay.Area = a;
    }

    /// <summary>DSH 主窗移动后，按本地偏移重算活动区；不依赖前端 screenX 的更新时机。</summary>
    static void RefreshAreaFromBase()
    {
        if (!AreaBaseSet || AreaBase.IsEmpty) return;
        var o = OwnerRectNow();
        if (o.IsEmpty) return;
        // f75：每次刷新都以当前真实客户区为准重建活动区。视频里的「拉小 DSH 小屏
        // 停在旧位置被裁没 / 拉大后活动区仍卡在旧窄宽」就是前端 resize 期间的上报
        // 没有到达宿主、而宿主只在 owner 移动时才刷新活动区造成的：缩小时被
        // Intersect(owner) 裁成窄区，拉大时因为 dx=dy=0 没人再刷新。这里直接
        // 按物理客户区 + 固定顶栏像素重建，任何缩放档位/任何上报时序都不会卡旧宽度。
        var c = OwnerClientRectNow();
        if (!c.IsEmpty)
        {
            var full = CanonicalAreaFromOwnerClient(c);
            if (!full.IsEmpty)
            {
                bool diff = Math.Abs(full.Width - AreaBase.Width) > 1
                         || Math.Abs(full.Height - AreaBase.Height) > 1
                         || Math.Abs(full.X - AreaBase.X) > 2
                         || Math.Abs(full.Y - AreaBase.Y) > 2;
                if (diff)
                {
                    int nowTick = Environment.TickCount;
                    if (nowTick - lastAreaCanonLogTick < 0 || nowTick - lastAreaCanonLogTick >= 500)
                    {
                        lastAreaCanonLogTick = nowTick;
                        W_("area sync to owner client: client=" + c + " topPx=" + ResolveAreaTopPx(c)
                           + " base=" + AreaBase + " -> " + full);
                    }
                    AreaBase = full;
                    AreaBaseOwner = o.Location;
                }
            }
        }
        var a = new Rectangle(AreaBase.X + (o.X - AreaBaseOwner.X),
                              AreaBase.Y + (o.Y - AreaBaseOwner.Y),
                              AreaBase.Width, AreaBase.Height);
        // 最后一道保险：再怎么样也不许越过 DSH 主窗本身。前端 area 如果带着
        // 旧 window.screenX，至少会被裁回 DSH 里面，而不是飞到桌面别处。
        var inside = Rectangle.Intersect(a, o);
        if (inside.Width >= 240 && inside.Height >= 160) a = inside;
        // DSH 被拖到屏幕边缘外时，小屏也不能跟着跑出可见屏幕，否则用户就“看不见它了”。
        var scr = Screen.FromRectangle(a).WorkingArea;
        var visible = Rectangle.Intersect(a, scr);
        if (visible.Width >= 240 && visible.Height >= 160) a = visible;
        MiniArea = a;
        if (overlay != null) overlay.Area = a;
    }

    /// <summary>
    /// 前端每 40ms 上报一次 area。拖动中它的绝对坐标可能滞后一截；
    /// 宽度/高度变化（右栏展开、窗口 resize）才整体重设，纯位移只信宿主自己算的。
    /// </summary>
    // f29 fix 1: throttled diagnostic timer for rejected area slivers (see ApplyUiArea).
    static int lastSliverLogTick;

    // f35 fix 1: throttled diagnostic timer for incoming area reports (see ApplyUiArea).
    static int lastAreaReportLogTick;

    static void ApplyUiArea(Rectangle a, int topFrac)
    {
        // f70：先按真实客户区归一化（高 DPI / 缩放错位时重建整窗活动区）。
        if (topFrac >= 0 && topFrac <= 400) AreaTopFrac = topFrac;
        a = NormalizeAreaFromFrontend(a, topFrac);
        // f35 fix 1: log every area report that reaches the host (throttled to 1/s).
        // f35 root-cause evidence (real machine, 2026-12-13): ui.json stayed frozen
        // at ax=590,ay=152,aw=1004,ah=636 (written 19:16) while the user toggled
        // the left sidebar and the right panel at 19:39-19:40 -> client.js
        // miniGeometry() / syncArea() never re-report on sidebar toggles, so
        // MiniArea keeps covering the whole DSH window and the mini can be dragged
        // onto the left sidebar and never shifts left when the right panel opens.
        // The f29 sliver gate is NOT involved: it only runs when AreaLooksValid()
        // fails, and the whole dsvd.log contains zero "area sliver rejected"
        // lines. A legit sidebar-toggle report would pass AreaLooksValid and be
        // rebased by the sizeChanged branch below. ABSENCE of this log line while
        // the user toggles a sidebar is the final proof the report never leaves
        // the frontend; its PRESENCE (with the new rect) proves the host accepted
        // and rebased it. Frontend fix proposal is pending team-lead decision.
        int reportLogTick = Environment.TickCount;
        if (reportLogTick - lastAreaReportLogTick < 0 || reportLogTick - lastAreaReportLogTick >= 1000)
        {
            lastAreaReportLogTick = reportLogTick;
            W_("area report a=" + a + " base=" + AreaBase + " baseSet=" + AreaBaseSet);
        }
        if (!AreaLooksValid(a))
        {
            // f28 fix 4: AreaLooksValid() also rejects a perfectly usable body
            // area when it no longer intersects any monitor working area (DSH
            // dragged to an edge / a partly captured window). Ignoring that report
            // left MiniArea stale and the mini parked at the OLD bottom-right,
            // sticking out of the current DSH body (screenshot 3). Rebase from the
            // fresh DSH HWND rect in that case, but only when the result can still
            // hold the 320x180 mini, so no jump / oscillation is introduced.
            if (a.Width >= MiniW && a.Height >= MiniH && a.X > -10000 && a.Y > -10000)
            {
                // f29 fix 1: the f28 acceptance gate (>= 320x180) was far too
                // loose. A stale / shifted report barely clipping the DSH HWND
                // produced a thin sliver that still passed, and RebaseArea
                // PERSISTED that sliver as AreaBase, so the mini's draggable
                // area inside DSH shrank to a small corner strip. Accept the
                // rebase only when the intersection keeps a realistic body
                // area (at least 480x300, the big window's minimum) AND still
                // covers at least half of the reported rect in BOTH
                // dimensions; otherwise ignore the report (pre-f28 behavior).
                // The mini still cannot stick out of DSH: ClampMini() always
                // ends with the ClampToDshClient() hard clamp.
                var owner = OwnerRectNow();
                if (owner.IsEmpty) return;   // f29 fix 1: no real owner geometry -> keep the last valid area (f27 behavior)
                var local = Rectangle.Intersect(a, owner);
                bool usable = !local.IsEmpty
                    && local.Width >= 480 && local.Height >= 300
                    && local.Width * 2 >= a.Width && local.Height * 2 >= a.Height;
                if (usable)
                {
                    RebaseArea(local, owner);
                    RefreshAreaFromBase();
                }
                else if (!local.IsEmpty && local.Width >= MiniW && local.Height >= MiniH)
                {
                    // f29 fix 1: this is exactly the sliver f28 used to accept.
                    // Log it (throttled) so a real-machine dsvd.log can confirm
                    // the root cause if the drag area ever looks small again.
                    int nowTick = Environment.TickCount;
                    if (nowTick - lastSliverLogTick < 0 || nowTick - lastSliverLogTick >= 1000)
                    {
                        lastSliverLogTick = nowTick;
                        W_("area sliver rejected local=" + local + " report=" + a + " owner=" + owner);
                    }
                }
            }
            return;
        }
        var o = OwnerRectNow();
        // owner 还没找到时先按绝对坐标放着；EnsureOwner 找到后会以它为零点重设。
        if (o.IsEmpty)
        {
            MiniArea = a;
            AreaBase = a;
            AreaBaseOwner = Point.Empty;
            AreaBaseSet = false;
            if (overlay != null) overlay.Area = a;
            return;
        }
        bool moving = Environment.TickCount - lastOwnerMoveTick < 300;
        bool sizeChanged = !AreaBaseSet || Math.Abs(a.Width - AreaBase.Width) > 12 || Math.Abs(a.Height - AreaBase.Height) > 12;
        bool near = !MiniArea.IsEmpty && Math.Abs(a.X - MiniArea.X) <= 48 && Math.Abs(a.Y - MiniArea.Y) <= 48;
        if (!AreaBaseSet || sizeChanged || (!moving && near))
        {
            RebaseArea(a, o);
        }
        RefreshAreaFromBase();
    }

    static void LoadView()
    {
        try
        {
            if (!File.Exists(UiPath)) return;
            string t = File.ReadAllText(UiPath, Encoding.UTF8);
            Mode = GetStr(t, "mode", Mode);
            int x = GetInt(t, "x", int.MinValue), y = GetInt(t, "y", int.MinValue);
            int w = GetInt(t, "w", MiniW), h = GetInt(t, "h", MiniH);
            if (x != int.MinValue && y != int.MinValue && x > -10000 && y > -10000) MiniRect = new Rectangle(x, y, w > 100 ? w : MiniW, h > 100 ? h : MiniH);
            int ax = GetInt(t, "ax", int.MinValue), ay = GetInt(t, "ay", int.MinValue);
            int aw = GetInt(t, "aw", 0), ah = GetInt(t, "ah", 0);
            if (ax != int.MinValue && ay != int.MinValue && aw > 0 && ah > 0)
            {
                var a = new Rectangle(ax, ay, aw, ah);
                if (AreaLooksValid(a)) MiniArea = a;
            }
            // ui.json 里的是上一次会话的绝对坐标，DSH 窗口可能已经换位置；
            // 只把它当初始兜底，等前端下一次 /view 上报后再建立相对偏移。
            AreaBaseSet = false;
            AreaBaseOwner = Point.Empty;
            W_("view: mode=" + Mode + " rect=" + MiniRect + " area=" + MiniArea);
        }
        catch (Exception e) { W_("view load failed " + e.Message); }
    }

    static void SaveView()
    {
        try
        {
            string json = "{\"mode\":\"" + Mode + "\"}";
            File.WriteAllText(ViewPath, json, Encoding.UTF8);
        }
        catch { }
    }

    static void CheckUi()
    {
        try
        {
            // f41-fix: DSH is gone (host hidden, 4s debounce running). Defer every
            // ui.json driven action -- a mode switch here would EnterBig/EnterMini
            // and pop the window back on screen. The stamp is intentionally NOT
            // consumed, so the pending request is applied after a restore.
            if (ownerGoneHidden) return;
            if (!File.Exists(UiPath)) return;
            var t = File.GetLastWriteTimeUtc(UiPath).Ticks.ToString() + ":" + new FileInfo(UiPath).Length;
            if (t == UiStamp) return;
            UiStamp = t;
            string s = File.ReadAllText(UiPath, Encoding.UTF8);
            string mode = GetStr(s, "mode", Mode);
            int x = GetInt(s, "x", int.MinValue), y = GetInt(s, "y", int.MinValue);
            int w = GetInt(s, "w", MiniW), h = GetInt(s, "h", MiniH);
            int ax = GetInt(s, "ax", int.MinValue), ay = GetInt(s, "ay", int.MinValue);
            int aw = GetInt(s, "aw", 0), ah = GetInt(s, "ah", 0);
            int atf = GetInt(s, "atf", -1);
            bool reset = GetInt(s, "reset", 0) == 1;
            // 前端上报的是绝对坐标；ApplyUiArea 会把它固定成「相对 DSH 主窗」的偏移，
            // 拖动时不会因为 screenX 滞后把 area 拉回旧位置，也不会和 FollowOwnerMove 双重平移。
            // f70：atf = 顶栏占视口高度千分比，用于高 DPI 下按真实客户区重建活动区。
            if (ax != int.MinValue && ay != int.MinValue && aw > 0 && ah > 0)
                ApplyUiArea(new Rectangle(ax, ay, aw, ah), atf);
            if (x != int.MinValue && y != int.MinValue && reset && x > -10000 && y > -10000)
                MiniRect = new Rectangle(x, y, w > 100 ? w : MiniW, h > 100 ? h : MiniH);

            if (mode != Mode)
            {
                /* f59/问题B③：兜底守住 big 模式不被 ui.json 的陈旧 mode 弹回 mini。
                   mini→big 是宿主侧 ⤢（ExpandMini→EnterBig）触发，view.json 已是 big，
                   但 ui.json.mode 可能仍停在 mini；前端开关设置时一次「只带 area」的
                   /view 会把这个陈旧 mini 重写进 ui.json，CheckUi 见戳变化就误判为
                   「用户要切 mini」。index.js 的 writeUi 已从源头优先用实时 status.mode，
                   这里再加一道宿主侧闸：suspended 刚解除（正在关设置）或大窗仍可见有
                   效时，忽略发往 mini 的陈旧切换；用户真正主动切 mini（点 X / 双击标题
                   栏 / 设置里明确选小屏）都走 EnterMini 直调，不经这条 ui.json 路径，
                   所以不会被误拦。 */
                if (Mode == "big" && mode == "mini" && form != null && form.IsHandleCreated &&
                    Visible && IsWindowVisible(form.Handle))
                {
                    W_("ui switch ignored: big->mini stale ui.json mode (settings close race)");
                    return;
                }
                W_("ui switch " + Mode + " -> " + mode);
                // f25/C: reset:true 表示前端显式给了小屏矩形（设置里打开、首次摆位等），
                // 这一次切 mini 必须按给定的矩形，不能被「从大窗缩回按 owner+偏移重算」覆盖。
                if (mode == "mini" && reset) explicitMiniRect = true;
                if (mode == "mini") EnterMini(true, true); else EnterBig(true);
            }
            // f24: while parked off-screen by the settings dialog, MiniScreenBounds()
            // is (-4000,-4000); clamping it here would yank the mini back on-screen.
            else if (Mode == "mini" && !animating && !settingsHidden)
            {
                if (reset) ApplyMiniBounds();
                else
                {
                    // 位置由 FollowOwnerMove 逐帧跟着 DSH 走；这里只兜底夹一次边界，
                    // 不再按 ui.json 的 delta 平移，否则前端一滞后就会双重位移。
                    var want = MiniScreenBounds();
                    if (want.IsEmpty) return;
                    if (!MiniArea.IsEmpty && !MiniArea.Contains(want))
                    {
                        var cr = ClampMini(want);
                        // f23: compare against the REAL rect, not the cached
                        // form.Bounds, or every drag frame looks "changed" and
                        // re-applies SetWindowPos (visible as jitter/inertia).
                        if (cr != want)
                        {
                            // f76：兜底夹紧同样只改显示位置，不覆盖 intended offset。
                            MiniRect = cr;
                            SetWindowPos(form.Handle, IntPtr.Zero, cr.X, cr.Y, cr.Width, cr.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                            if (overlay != null && overlay.Visible) overlay.Follow();
                        }
                    }
                }
            }
        }
        catch (Exception e) { W_("ui check failed " + e.Message); }
    }

    static Rectangle ClampMini(Rectangle r)
    {
        Rectangle result = r;
        if (!MiniArea.IsEmpty && AreaLooksValid(MiniArea))
        {
            int maxX = Math.Max(MiniArea.Left, MiniArea.Right - r.Width);
            int maxY = Math.Max(MiniArea.Top, MiniArea.Bottom - r.Height);
            int x = Math.Min(Math.Max(r.X, MiniArea.Left), maxX);
            int y = Math.Min(Math.Max(r.Y, MiniArea.Top), maxY);
            result = new Rectangle(x, y, r.Width, r.Height);
        }
        // f28 fix 4: last-resort HARD bound using a FRESH DSH client rect.
        // The old code returned r unchanged whenever MiniArea was empty/invalid
        // or stale, so when the DSH window was dragged to an edge / half-captured
        // the mini could be left sticking out past the DSH body (screenshot 3).
        // This is only an outer bound; in the normal follow path MiniArea is a
        // subset of the client rect, so nothing changes there.
        return ClampToDshClient(result);
    }

    /// <summary>
    /// f28 fix 4: keep the mini inside the DSH client rect (real HWND geometry)
    /// and, when possible, inside the visible working area. Never resizes the
    /// mini (320x180 stays intact) and never moves it when the bound cannot fit.
    /// </summary>
    static Rectangle ClampToDshClient(Rectangle r)
    {
        if (r.Width < 2 || r.Height < 2 || dshOwner == IntPtr.Zero || !IsWindow(dshOwner)) return r;
        try
        {
            RECT cr;
            POINT origin = new POINT { X = 0, Y = 0 };
            if (!GetClientRect(dshOwner, out cr) || !ClientToScreen(dshOwner, ref origin)) return r;
            int cw = cr.R - cr.L, ch = cr.B - cr.T;
            if (cw < 240 || ch < 160) return r;
            Rectangle bounds = new Rectangle(origin.X, origin.Y, cw, ch);
            // Only prefer the on-screen part when it can still hold the mini;
            // if DSH is mostly off-screen we keep the client bound rather than
            // teleporting the mini away from its owner.
            Rectangle visible = Rectangle.Intersect(bounds, Screen.FromRectangle(bounds).WorkingArea);
            if (visible.Width >= r.Width && visible.Height >= r.Height) bounds = visible;
            if (bounds.Width < r.Width || bounds.Height < r.Height) return r;
            int x = Math.Min(Math.Max(r.X, bounds.Left), bounds.Right - r.Width);
            int y = Math.Min(Math.Max(r.Y, bounds.Top), bounds.Bottom - r.Height);
            if (x != r.X || y != r.Y) return new Rectangle(x, y, r.Width, r.Height);
        }
        catch { }
        return r;
    }

    static void ApplyMiniBounds()
    {
        if (form == null || !form.IsHandleCreated || PreparedHidden) return;
        var r = ClampMini(MiniRect);
        MiniRect = r;
        SetWindowPos(form.Handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        // rebase the follow offset whenever the mini rect is explicitly set
        // (e.g. the user dragged it) so absolute following uses the new spot.
        RECT o;
        if (dshOwner != IntPtr.Zero && GetWindowRect(dshOwner, out o))
        {
            miniOwnerOffset = new Point(r.X - o.L, r.Y - o.T);
            miniOffsetSet = true;
            lastOwnerRect = o;
        }
        if (overlay != null && overlay.Visible) overlay.Follow();
    }

    /// <summary>
    /// f76：用户在 MiniOverlay 上亲手把小屏拖到新位置后，调用这里把该位置
    /// 记为新的 intended offset。与宿主自动 Clamp 不同，这是用户明确意图，
    /// 必须覆盖 miniOwnerOffset，否则后续移动 DSH 或用右边框拉宽时小屏会弹回旧位。
    /// </summary>
    public static void CommitMiniDrag()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            if (Mode != "mini" || settingsHidden) return;
            var mr = MiniScreenBounds();
            if (mr.IsEmpty) return;
            RECT o;
            if (dshOwner == IntPtr.Zero || !GetWindowRect(dshOwner, out o)) return;
            MiniRect = new Rectangle(mr.X, mr.Y, mr.Width, mr.Height);
            miniOwnerOffset = new Point(mr.X - o.L, mr.Y - o.T);
            miniOffsetSet = true;
            lastOwnerRect = o;
            W_("mini user drag offset=" + miniOwnerOffset + " rect=" + MiniRect);
        }
        catch { }
    }

    static bool IsAppWindow(IntPtr h)
    {
        try
        {
            if (h == IntPtr.Zero || !IsWindowVisible(h)) return false;
            var sb = new StringBuilder(256); GetClassName(h, sb, 256);
            if (!sb.ToString().StartsWith("Chrome_WidgetWin")) return false;
            RECT r; GetWindowRect(h, out r);
            if ((r.R - r.L) < 600 || (r.B - r.T) < 400) return false;
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return false;
            var p = Process.GetProcessById((int)pid);
            // 只认 DSH 自己。豆包主窗是全屏透明窗，绝不能拿来当 owner，
            // 否则小屏会挂到豆包下面：DSH 关了它还在、拖 DSH 它不跟、设置压不住它。
            return string.Equals(p.ProcessName, "DeepSeek Harness", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static int ownerLogAt;   // f55/perf：owner 找不到时每 200ms 写一行日志，节流到 2s
    static IntPtr lastLoggedOwner = new IntPtr(-1);  // 初值不可能等于真实窗口句柄，确保首行必记
    static void FindDshOwner()
    {
        try
        {
            // DSH 可能同时有主窗、设置窗、DevTools 等多个 Chrome_WidgetWin。
            // 永远取其中面积最大的可见主窗，避免把设置窗/豆包窗当成 owner。
            IntPtr best = IntPtr.Zero; int bestArea = 0;
            EnumWindows((h, l) =>
            {
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == 0 || !IsWindowVisible(h)) return true;
                var sb = new StringBuilder(256); GetClassName(h, sb, 256);
                if (!sb.ToString().StartsWith("Chrome_WidgetWin")) return true;
                try
                {
                    var p = Process.GetProcessById((int)pid);
                    if (!string.Equals(p.ProcessName, "DeepSeek Harness", StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { return true; }
                RECT r; GetWindowRect(h, out r);
                int area = (r.R - r.L) * (r.B - r.T);
                if (area > bestArea) { bestArea = area; best = h; }
                return true;
            }, IntPtr.Zero);
            dshOwner = best;
            // f55/perf：owner 失联时本函数会被 200ms 轮询反复调用，日志刷屏且拼字符串有成本；
            // 只在状态变化或距上次 >=2s 时写。
            int tick = Environment.TickCount;
            if (best != lastLoggedOwner || tick - ownerLogAt >= 2000)
            {
                ownerLogAt = tick; lastLoggedOwner = best;
                W_("dsh owner=0x" + dshOwner.ToInt64().ToString("X") + " area=" + bestArea);
            }
        }
        catch (Exception e) { W_("owner failed " + e.Message); }
    }

    static int ownerCheckAt;
    static void EnsureOwner()
    {
        int now = Environment.TickCount;
        if (now - ownerCheckAt < 500) return;
        ownerCheckAt = now;
        if (Mode != "mini") return;

        // owner 还在：可见就正常；隐藏/最小化就交给 SyncOwnerState 藏小屏，
        // 绝不能在这里重新 FindDshOwner —— 最小化窗口的 rect 只有几十像素，
        // 会把 lastOwnerRect / MiniArea 一起带偏，恢复后小屏直接飞到左下角。
        if (dshOwner != IntPtr.Zero && IsWindow(dshOwner))
        {
            if (IsWindowVisible(dshOwner) && !IsIconic(dshOwner)) return;
            return;
        }

        IntPtr old = dshOwner;
        FindDshOwner();
        W_("owner refreshed 0x" + old.ToInt64().ToString("X") + " -> 0x" + dshOwner.ToInt64().ToString("X"));

        if (dshOwner != IntPtr.Zero)
        {
            SetWindowLongPtr(form.Handle, GWLP_HWNDPARENT, dshOwner);
            lastOwnerClientRect = OwnerClientRectNow();
            if (AreaBaseSet) RefreshAreaFromBase();
            lastOwnerRect = ReadOwnerRect();
            if (ownerAutoHidden) RestoreMiniForOwner();
        }
    }

    /// <summary>
    /// f30 fix 2: the host is a standalone process; when DSH exits it used to
    /// stay behind forever (handoff §1.1, log spam "dsh owner=0x0"). Poll()
    /// calls this every 200ms. DSH counts as gone only when the "DeepSeek
    /// Harness" process is absent CONTINUOUSLY for >=4s. Every false-kill risk
    /// keeps the process alive, so none of them can trigger this: DSH minimized
    /// (IsWindow stays true), lock screen / session switch, the settings page's
    /// stopHost+spawnHost (that only restarts the host itself), and a quick DSH
    /// restart resets the debounce. If a relaunched DSH later spawns a fresh
    /// host via /open, the self-heal path is unchanged.
    /// On a confirmed exit: stop animations, hide all UI, write a final status
    /// (visible:false), drop the dot-armed marker, disconnect RDP and exit.
    /// settings-panel.json / suspended.flag are deliberately KEPT: a relaunched
    /// DSH with the settings dialog still open needs them for the fresh host's
    /// first-frame park (0.5.22 removed the startup delete on purpose).
    /// <para>
    /// f41-fix (user bug "放大成窗口模式后退出 DSH，大窗还残留约 4 秒"): the 4s
    /// debounce is a PROCESS-lifetime guard, not a visibility one. The moment the
    /// DSH process disappears the host now hides every visible layer at once
    /// (HideForOwnerGone) so the user sees "DSH quits -> virtual desktop gone"
    /// immediately in BOTH modes, then the process keeps living silently for the
    /// remaining 4s and exits here exactly as before. If DSH re-appears inside
    /// that window (update/restart gap) RestoreAfterOwnerGone puts the UI back and
    /// the debounce is cleared, so a relaunched DSH never inherits a hidden host.
    /// </para>
    /// </summary>
    static void OwnerExitWatchdog()
    {
        bool dshRunning;
        try { dshRunning = Process.GetProcessesByName("DeepSeek Harness").Length > 0; }
        catch { return; }                      // cannot tell -> never self-exit
        if (dshRunning)
        {
            // f41-fix: DSH came back inside the debounce (restart / update gap).
            // The host was hidden the instant the process vanished, so it MUST be
            // brought back here before clearing the debounce -- otherwise a
            // relaunched DSH would own a permanently invisible host window.
            if (ownerGoneHidden)
            {
                ownerGoneHidden = false;
                try { RestoreAfterOwnerGone(); } catch { }
                W_("dsh back: restored before exit");
            }
            if (dshKillArmed)
            {
                // f56 只读诊断 + 误触发收紧：DSH 在 400ms 确认窗口内回来 = 进程名抖动，
                // 绝不发 KILLAPPS（用户刚打开的应用不会被误杀）。
                dshKillArmed = false;
                W_("dsh back within kill-confirm window: KILLAPPS cancelled");
            }
            dshGoneSince = 0;
            return;
        }
        int now = Environment.TickCount;
        if (dshGoneSince == 0)
        {
            dshGoneSince = now;
            dshKillArmed = true;
            W_("dsh process gone, self-exit armed (4s)");
            // f41-fix: the 4s debounce is kept for the PROCESS exit (it protects a
            // short DSH restart gap from a false kill), but the user must never
            // stare at a naked big window for those 4 seconds. Hide every layer
            // the host owns RIGHT NOW: "DSH quits -> virtual desktop disappears"
            // is instant in both big and mini mode, while the process keeps
            // living silently and exits through the unchanged path below.
            ownerGoneHidden = true;
            try { HideForOwnerGone(); }
            catch (Exception e) { W_("dsh gone: instant hide failed " + e.Message); }
            W_("dsh gone: hide immediately (still armed 4s)");
            // f56（用户 bug：虚拟桌面里 Edge 打不开 / 刚开的 Edge 被清理）：
            // f55 把 KILLAPPS 放在这里（首次检测 DSH 消失的那一帧）。DSH 更新/重启时
            // 进程名短暂消失也会命中，刚打开的子会话应用被误杀。现在这里只 arm，
            // 下一帧 < KillConfirmMs(400ms) 内 DSH 回来则整段取消（见上面 dshRunning 分支），
            // 确认仍不在才在下方发 KILLAPPS。f55「退出再进无残留」的修复语义不变：
            // 真实退出远大于 400ms，照样在宿主自退前清理；4s 防抖只管进程何时退出。
            W_("dsh gone: KILLAPPS armed, confirm in " + DshKillConfirmMs + "ms");
            return;
        }
        int goneMs = now - dshGoneSince;
        // f56：400ms 双帧确认（Poll 200ms 一帧）——DSH 进程名抖动不会误杀子会话应用。
        // 只在确认仍不在时清理一次；dshKillArmed 保证幂等，DSH 回来会清掉它。
        if (dshKillArmed && goneMs >= DshKillConfirmMs)
        {
            dshKillArmed = false;
            W_("dsh gone confirmed " + goneMs + "ms: killing child session apps (reason=dsh-gone-confirmed)");
            KillChildSessionApps();
        }
        if (goneMs < 4000) return;
        dshGoneSince = 0;
        // f56 safety net：极端情况下 Poll 卡住导致 400ms 分支没跑到，自退前兜底清一次。
        if (dshKillArmed)
        {
            dshKillArmed = false;
            W_("dsh gone >4s: fallback KILLAPPS (reason=exit-fallback)");
            KillChildSessionApps();
        }
        W_("dsh gone >4s: host self-exit");
        try { Status(false, 0, "dsh-gone"); } catch { }   // final status.json: visible:false
        try { CancelAnimation(); } catch { }
        try { StopTitleBarReveal(true); } catch { }
        try { HideOverlay(); } catch { }
        // Owner is gone, so the RDP-safe park trick is no longer needed here;
        // a plain hide is fine because the process is about to exit anyway.
        try { if (form != null && form.IsHandleCreated) ShowWindow(form.Handle, SW_HIDE); } catch { }
        try
        {
            string dotFlag = Path.Combine(Dir, "dot-armed.flag");
            if (File.Exists(dotFlag)) File.Delete(dotFlag);   // dot marker is meaningless without DSH
        }
        catch { }
        // f56：KILLAPPS 已在 400ms 确认分支（或本函数上面的兜底）执行过，
        // 这里只做 Disconnect + Exit，不再重复清理。
        try
        {
            if (ocx != null) ocx.GetType().InvokeMember("Disconnect",
                System.Reflection.BindingFlags.InvokeMethod, null, ocx, null);
        }
        catch { }
        Application.Exit();
    }

    /// <summary>f57：一次性只读诊断（不注入、不 Kill、不写注册表、不改任何状态）。
    /// 用户报「浏览器在里面依旧打不开」，需要一个不刷屏的基线：宿主第一次真正进入
    /// big 可见态时打一行，记录 msedge 在主会话 / 子会话各有多少个进程。
    /// 判定含义：child>0 但用户看不到窗口 ⇒ 进程起了但窗口没建/被跨会话判定挡住；
    /// child==0 ⇒ 子会话里根本没起来（profile 单例/启动即退）。
    /// 注意：子会话进程的 MainWindowHandle 在宿主所在会话读出来恒为 0，是 API 限制，
    /// 不代表「没有窗口」，所以这里只统计进程数，不统计 hwnd。</summary>
    static bool edgeStateLogged;
    static void LogEdgeStateOnce(string why)
    {
        if (edgeStateLogged) return;
        edgeStateLogged = true;
        try
        {
            int console = -1;
            try { console = Process.GetCurrentProcess().SessionId; } catch { }
            uint childId = 0;
            int child = -1;
            try { if (WTSGetChildSessionId(out childId)) child = (int)childId; } catch { }
            int total = 0, inConsole = 0, inChild = 0, other = 0, titled = 0;
            Process[] edges = Process.GetProcessesByName("msedge");
            total = edges.Length;
            for (int i = 0; i < edges.Length; i++)
            {
                Process ep = edges[i];
                try
                {
                    int sid = -1;
                    try { sid = ep.SessionId; } catch { }
                    if (sid == console) inConsole++;
                    else if (child > 0 && sid == child) inChild++;
                    else other++;
                    try { if (!string.IsNullOrEmpty(ep.MainWindowTitle)) titled++; } catch { }
                }
                catch { }
                finally { try { ep.Dispose(); } catch { } }
            }
            // f57：+ 主会话 Edge 是否正拿着默认个人资料的独占锁（Chromium 的
            // `<User Data>\lockfile`）。被占用 ⇒ 子会话里用同一份个人资料起的 msedge 拿不到锁，
            // 会走「已有实例持有该资料」分支直接退出（跨会话无法把窗口交给主会话的实例），
            // 用户看到的就是「在虚拟桌面里点 Edge 没反应」。只读探测：独占方式开一次、立刻关。
            string lockState = "unknown";
            try
            {
                string lockPath = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Microsoft", "Edge", "User Data", "lockfile");
                if (!System.IO.File.Exists(lockPath)) lockState = "absent";
                else
                {
                    using (var fs = new System.IO.FileStream(lockPath, System.IO.FileMode.Open,
                        System.IO.FileAccess.Read, System.IO.FileShare.None)) { }
                    lockState = "free";
                }
            }
            catch (System.IO.IOException) { lockState = "HELD-by-running-browser"; }
            catch (UnauthorizedAccessException) { lockState = "held-or-denied"; }
            catch (Exception e) { lockState = "probe-" + e.GetType().Name; }
            W_("edge state (" + why + "): total=" + total + " console(" + console + ")=" + inConsole
               + " child(" + child + ")=" + inChild + " other=" + other + " titled=" + titled
               + " defaultProfileLock=" + lockState);
        }
        catch (Exception e) { W_("edge state probe failed " + e.GetType().Name); }
    }

    /// <summary>
    /// f43：真正退出前经 dsvd_input 管道让子会话的 guestkey 结束所有用户应用。
    /// f56：由 OwnerExitWatchdog 的「400ms 双帧确认」分支调用（真实退出仍会走到），
    /// 4s 出口仅作极端兜底；DSH 在 400ms 内回来时取消，不误杀子会话应用。
    /// 一次连接，Connect(200) + Task.Wait(500)（合计约 500ms 上限），不无限阻塞 UI 线程；
    /// 任何异常/超时都只记日志，随后照常 Disconnect + Exit，绝不把宿主卡在退出路径。
    /// </summary>
    static void KillChildSessionApps()
    {
        W_("dsh gone: killing child session apps...");
        // f56 只读诊断（不改判定链、不注入）：发出 KILLAPPS 前记录 msedge 等用户进程的
        // pid/会话/标题，便于真机确认「是退出清理杀掉 Edge」还是「Edge 根本没启动起来」。
        // 只 Process.GetProcessesByName + 读属性，不 Kill、不写注册表、不碰真实桌面。
        try
        {
            Process[] edges = Process.GetProcessesByName("msedge");
            for (int i = 0; i < edges.Length; i++)
            {
                Process ep = edges[i];
                try
                {
                    W_("killapps diag: msedge pid=" + ep.Id + " session=" + ep.SessionId
                       + " title=" + (ep.MainWindowTitle ?? "") + " hwnd=" + ep.MainWindowHandle.ToInt64().ToString("X"));
                }
                catch { }
                finally { try { ep.Dispose(); } catch { } }
            }
            W_("killapps diag: msedge count=" + edges.Length + " consoleSession="
               + Process.GetCurrentProcess().SessionId);
        }
        catch (Exception e) { W_("killapps diag failed " + e.GetType().Name); }
        const int AckTimeoutMs = 500;
        bool acked = false;
        int killed = -1;
        try
        {
            using (var pipe = new System.IO.Pipes.NamedPipeClientStream(".", "dsvd_input",
                System.IO.Pipes.PipeDirection.InOut))
            {
                pipe.Connect(200);
                var sw = new System.IO.StreamWriter(pipe, new System.Text.UTF8Encoding(false));
                sw.WriteLine("KILLAPPS");
                sw.Flush();
                W_("kill cmd sent, waiting ack...");
                // f45: 不再设置 PipeStream 的超时属性（setter 会直接抛 InvalidOperationException）。
                // 后台任务读回执 + Wait(硬超时)，UI 线程最多阻塞 AckTimeoutMs 毫秒。
                var sr = new System.IO.StreamReader(pipe, new System.Text.UTF8Encoding(false));
                System.Threading.Tasks.Task<string> readTask =
                    System.Threading.Tasks.Task.Factory.StartNew<string>(() => sr.ReadLine());
                bool done = false;
                bool readFaulted = false;
                try
                {
                    done = readTask.Wait(AckTimeoutMs);
                }
                catch (System.AggregateException ae)
                {
                    // Wait 把读取异常包成 AggregateException：取最内层真实原因记日志。
                    readFaulted = true;
                    System.Exception inner = ae.InnerExceptions.Count > 0 ? ae.InnerExceptions[0] : ae;
                    W_("kill ack read failed " + inner.GetType().Name + " " + inner.Message);
                }
                catch (System.Exception e)
                {
                    readFaulted = true;
                    W_("kill ack read failed " + e.GetType().Name + " " + e.Message);
                }
                if (done && readTask.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                {
                    string reply = readTask.Result;
                    if (reply != null && reply.StartsWith("KILLAPPS_DONE", StringComparison.OrdinalIgnoreCase))
                    {
                        acked = true;
                        killed = 0;   // 收到回执即视为清理成功；解析到计数再覆盖
                        string[] parts = reply.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        int n;
                        if (parts.Length >= 2 && int.TryParse(parts[1], out n)) killed = n;
                    }
                    else if (reply != null)
                    {
                        W_("child apps cleanup unexpected reply: " + reply);
                    }
                    else
                    {
                        W_("kill ack EOF (guestkey closed pipe)");
                    }
                }
                else if (!done && !readFaulted)
                {
                    W_("kill ack timeout (" + AckTimeoutMs + "ms), disconnect anyway");
                    // 超时后 readTask 仍挂在管道读上；Observe 掉随后因 Dispose 产生的异常。
                    readTask.ContinueWith(delegate (System.Threading.Tasks.Task<string> t)
                        { System.Exception ignored = t.Exception; },
                        System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                }
            }
        }
        catch (System.Exception e)
        {
            W_("child apps cleanup pipe failed " + e.GetType().Name + " " + e.Message);
        }
        if (acked) W_("child apps cleaned: " + killed);
        else W_("kill failed/timeout, disconnect anyway");
    }

    /// <summary>
    /// f41-fix: the USER-VISIBLE half of the DSH-exit sequence. Called at the exact
    /// instant the "DeepSeek Harness" process disappears — i.e. 4 seconds BEFORE the
    /// process itself goes away — so the user sees "DSH quits -> virtual desktop
    /// gone" immediately instead of a naked big window for the whole debounce.
    /// <para>
    /// Everything the host draws must be hidden here, because the debounce is a
    /// PROCESS-lifetime timer, not a visibility timer:
    /// <list type="bullet">
    /// <item>big mode: the sizable window itself (title bar + black RDP client area)</item>
    /// <item>mini mode: the mini window + the dot/button overlay layer</item>
    /// <item>animation leftovers: zoom snapshot (TOPMOST, would freeze the last
    /// frame on screen), title-bar reveal snapshot, settings peek slice</item>
    /// </list>
    /// </para>
    /// Deliberately NO Application.Exit and no RDP Disconnect here: a DSH that comes
    /// back inside the debounce window (update / restart) must be able to restore the
    /// host, see RestoreAfterOwnerGone().
    /// </summary>
    static void HideForOwnerGone()
    {
        if (form == null || !form.IsHandleCreated) return;
        // Kill the animations + their snapshot layers FIRST: the zoom snapshot is a
        // TOPMOST window holding the last painted frame; hiding the host form alone
        // would leave that frozen "desktop" on screen until it dismissed itself.
        // Grab the reveal snapshot BEFORE CancelAnimation(): its StopTitleBarReveal
        // call nulls titleRevealSnap, and once the zoom animation has completed the
        // reveal snapshot is no longer animSnapshot either (that field is cleared in
        // the completion callback), so nothing else would ever hide it.
        SnapshotOverlay revealSnap = titleRevealSnap;
        try { CancelAnimation(); } catch { }
        try { StopTitleBarReveal(true); } catch { }
        try { if (revealSnap != null && !revealSnap.IsDisposed) revealSnap.Hide(); } catch { }
        try { if (animSnapshot != null) { animSnapshot.Dismiss(); animSnapshot = null; } } catch { }
        try { DismissSettingsPeek(false); } catch { }
        // The mini reveal chain may be in flight; a tick now would re-show the
        // window (see the f41-fix guard inside TickMiniReveal).
        try { if (revealTimer != null) revealTimer.Stop(); } catch { }
        HideOverlay();
        // SW_HIDE covers the RDP ActiveX surface too (child HWND of form) and the
        // drag-resize preview PictureBox. Same call the 4s exit path already used;
        // here it happens 4s earlier and is reversible.
        ShowWindow(form.Handle, SW_HIDE);
    }

    /// <summary>
    /// f41-fix: undo HideForOwnerGone(). Only called when the DSH process re-appears
    /// inside the 4s debounce, i.e. the "exit" was a restart/update gap, not a quit.
    /// Restores exactly what the CURRENT mode would normally show (big: opaque,
    /// visible, raised but not activated; mini: at MiniRect with its overlay), and
    /// re-checks every other hide reason first so a host that the dot, the settings
    /// dialog or a suspend had hidden stays hidden.
    /// </summary>
    static void RestoreAfterOwnerGone()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            // The dot owns a real SW_HIDE state; leave it exactly as it was.
            if (!Visible) return;
            // settingsHidden / PreparedHidden are PARK states: the host is kept at
            // 1% opacity (off-screen at -4000 for the settings dialog) and the code
            // deliberately keeps that HWND SHOWN so the RDP session survives. Hand
            // it back in that parked shape -- never visible -- instead of leaving it
            // SW_HIDDEN, which is the one thing those paths must not do.
            if (settingsHidden || PreparedHidden)
            {
                if (!IsWindowVisible(form.Handle)) ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
                W_("owner-gone restore: re-shown parked (settings=" + settingsHidden +
                   " prepared=" + PreparedHidden + ")");
                return;
            }
            if (suspended || ownerAutoHidden) return;
            if (Mode == "mini")
            {
                if (axParked) RestoreRdpSurface();
                // Never reveal a mini that has not painted its first frame yet: a
                // 100% opaque black window is worse than a hidden one. Hand it back
                // to the normal reveal chain (TickMiniReveal -> Opacity 1).
                form.Opacity = miniReady ? 1 : 0.01;
                form.ShowInTaskbar = false;
                var r = ClampMini(MiniRect);
                MiniRect = r;
                SettingsCut = ReadSettingsPanel();
                ApplyMiniRegion(r.Width, r.Height);
                ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
                SetWindowPos(form.Handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
                             SWP_NOZORDER | SWP_NOACTIVATE);
                EnsureOverlay();
                RaiseMini();
                if (!miniReady) StartMiniReveal();
            }
            else
            {
                form.Opacity = 1;
                form.ShowInTaskbar = true;
                // bigOwnerHidden is a SECOND hide reason (SyncOwnerState parks the
                // big window at -4000 @1%). If it is latched, do not pop the window
                // at the parked spot -- that path re-shows it at bigOwnerRect itself.
                if (!bigOwnerHidden) RaiseBig(false);   // show + raise without stealing focus
            }
            W_("owner-gone restore mode=" + Mode + " opacity=" + form.Opacity);
        }
        catch (Exception e) { W_("owner-gone restore failed " + e.Message); }
    }

    static RECT ReadOwnerRect()
    {
        RECT r = new RECT();
        try { if (dshOwner != IntPtr.Zero) GetWindowRect(dshOwner, out r); } catch { }
        return r;
    }

    /// <summary>DSH 主窗被关到托盘/最小化/切到别的虚拟桌面时，小屏不能留在桌面上。</summary>
    static bool IsCloaked(IntPtr h)
    {
        try
        {
            int v;
            return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0; // DWMWA_CLOAKED
        }
        catch { return false; }
    }

    /// <summary>
    /// handoff §5.3: status.visible must mean "the user can actually see it".
    /// A parked window (mini owner-hidden, big owner-hidden, or PrepareHidden)
    /// is off-screen at 1% opacity, so it counts as not visible.
    /// </summary>
    static bool IsReallyOnScreen()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return false;
            if (!IsWindowVisible(form.Handle)) return false;
            if (form.Left < -1000 || form.Top < -1000) return false;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// f23: the mini's REAL screen rect. WinForms caches Left/Top and only refreshes
    /// them on WM_MOVE; during a fast owner drag SetWindowPos outruns that cache by
    /// one or more frames. Every geometry decision (region hole, cover test, follow
    /// offset) must use the actual HWND rect, otherwise the computed hole/cut drifts
    /// from the real window and the mini looks "cut off / stuck" or lags behind DSH.
    /// </summary>
    static Rectangle MiniScreenBounds()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return Rectangle.Empty;
            RECT r;
            if (!GetWindowRect(form.Handle, out r)) return Rectangle.Empty;
            return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
        }
        catch { return Rectangle.Empty; }
    }

    static void SyncOwnerState()
    {
        // handoff §5.4: big window must follow DSH owner too. Never SW_HIDE an
        // RDP host (it disconnects after ~15s) — park it off-screen at 1%
        // opacity, the same trick StartHidden/PreparedHidden already uses.
        if (Mode == "big")
        {
            if (form == null || !form.IsHandleCreated) return;
            bool gone = dshOwner == IntPtr.Zero || !IsWindow(dshOwner)
                        || !IsWindowVisible(dshOwner) || IsIconic(dshOwner) || IsCloaked(dshOwner);
            if (gone && !bigOwnerHidden && Visible)
            {
                bigOwnerHidden = true;
                bigOwnerRect = form.Bounds;
                try
                {
                    form.Opacity = 0.01;
                    form.ShowInTaskbar = false;
                    SetWindowPos(form.Handle, IntPtr.Zero, -4000, -4000, form.Width, form.Height,
                                 SWP_NOZORDER | SWP_NOACTIVATE);
                    HideOverlay();
                    W_("big hidden (dsh owner hidden/minimized)");
                    Status(true, 1, "hidden by owner");
                } catch { }
            }
            else if (!gone && bigOwnerHidden)
            {
                bigOwnerHidden = false;
                try
                {
                    var r = bigOwnerRect.Width > 100 ? bigOwnerRect : form.Bounds;
                    form.Opacity = 1;
                    form.ShowInTaskbar = true;
                    SetWindowPos(form.Handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height,
                                 SWP_NOZORDER | SWP_NOACTIVATE);
                    RaiseBig();
                    if (Visible) EnsureOverlay();
                    W_("big restored (dsh owner visible)");
                    Status(true, 1, "ready");
                } catch { }
            }
            return;
        }

        if (Mode != "mini") return;
        // f64：mini 不存在 suspended 语义，陈旧值在这里顺手清掉（见 SyncSuspend / FinishMini）。
        if (suspended) suspended = false;
        // 设置关掉后 Windows 有时把前台交给无激活的小屏窗体；把焦点还给 DSH，
        // 否则用户看起来是“小屏还在，但键盘打不进对话”。
        IntPtr fg = GetForegroundWindow();
        if (form != null && form.IsHandleCreated && fg == form.Handle &&
            Environment.TickCount - lastFocusFix > 500)
        {
            lastFocusFix = Environment.TickCount;
            ActivateDshOwner();
        }
        // f23/bug2: 单帧坏采样不再立即 Hide。快速左右拖 DSH 时 DWM 会瞬时 cloak、
        // owner 矩形会抖一帧，旧代码一次误判就 ShowWindow(SW_HIDE) 并置
        // ownerAutoHidden，而 FollowOwnerMove 见到该标志就彻底不跟，恢复条件又
        // 很难再满足 —— 小屏就此消失。这里要求异常连续保持 >=180ms 才收起。
        // f64（用户 bug：一录屏 / 一截屏，小屏就自动隐藏，绿点亮起且再点也不出来）：
        // 只认「DSH 自己不可用」（退出 / 最小化 / cloak）。不再枚举 z-order 判
        // 「被别的窗口遮挡」——截图工具的全屏遮罩、录屏悬浮条、Game Bar、输入法候选
        // 都会与 mini 矩形相交，旧逻辑会在用户录屏/截图那一刻把 ownerAutoHidden
        // 置 true 并 SW_HIDE 小屏。小屏本来就是悬浮窗，浮在其他窗口之上是预期行为。
        bool ownerUnhealthy = dshOwner == IntPtr.Zero || !IsWindow(dshOwner)
            || !IsWindowVisible(dshOwner) || IsIconic(dshOwner) || IsCloaked(dshOwner);
        if (ownerUnhealthy)
        {
            if (ownerBadSince == 0) ownerBadSince = Environment.TickCount;
            if (Environment.TickCount - ownerBadSince >= 180) HideMiniForOwner();
        }
        else
        {
            ownerBadSince = 0;
            RestoreMiniForOwner();
        }
    }

    /// <summary>
    /// f64：本函数已从 ownerUnhealthy 中移除，不再决定小屏显隐（仅保留作诊断参考）。
    /// 旧语义「枚举 DSH 上方窗口，任一其他进程窗口与 mini 相交就收起」在录屏/截屏时
    /// 必然误伤：截图工具的全屏遮罩、录屏悬浮条、Game Bar 都属于「其他进程窗口」。
    /// </summary>
    static bool OwnerVisibleAtMini()
    {
        if (form == null || !form.IsHandleCreated) return false;
        // f23/bug2: use the real HWND rect, not WinForms' cached Left/Top. While DSH
        // is being dragged the cache lags, so an old mini rect can still intersect a
        // window that has already moved away -> false "covered" -> mini disappears.
        var mini = MiniScreenBounds();
        if (mini.IsEmpty) return false;
        uint dshPid = 0, ownPid = (uint)Process.GetCurrentProcess().Id;
        GetWindowThreadProcessId(dshOwner, out dshPid);
        bool foundDsh = false, covered = false;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            if (h == dshOwner) { foundDsh = true; return false; }
            if (!foundDsh && IsWindowVisible(h) && !IsIconic(h) && !IsCloaked(h))
            {
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid != 0 && pid != dshPid && pid != ownPid)
                {
                    RECT r;
                    if (GetWindowRect(h, out r) &&
                        Rectangle.FromLTRB(r.L, r.T, r.R, r.B).IntersectsWith(mini))
                    {
                        covered = true;
                        return false;
                    }
                }
            }
            return true;
        }, IntPtr.Zero);
        return foundDsh && !covered;
    }

    static void HideMiniForOwner()
    {
        bigOwnerHidden = false;   // modes are mutually exclusive; never leave stale flags
        ownerBadSince = 0;
        if (ownerAutoHidden) return;
        ownerAutoHidden = true;
        try
        {
            // f23: do NOT permanently stop the reveal timer here. It is the only
            // path that restores the parked RDP surface; stopping it can strand
            // axParked=true and leave a black/stale mini after an owner flicker.
            // TickMiniReveal already no-ops while the form is not visible.
            // f24: if the settings dialog already parked the mini off-screen,
            // leave the HWND SHOWN — a true SW_HIDE for the whole dialog
            // lifetime would risk the ~15s RDP disconnect.
            if (form != null && form.IsHandleCreated)
            {
                if (settingsHidden) HideOverlay();
                else { form.Opacity = 1; ShowWindow(form.Handle, SW_HIDE); }
            }
            if (settingsPeek != null) { try { settingsPeek.Hide(); } catch { } }
            HideOverlay();
            W_("mini hidden (dsh owner hidden/minimized)");
        }
        catch { }
    }

    static void RestoreMiniForOwner()
    {
        ownerBadSince = 0;
        if (!ownerAutoHidden) return;
        ownerAutoHidden = false;
        try
        {
            // f24: a settings dialog is an independent hide reason. Do not let
            // an owner restore reveal the mini while the dialog is still open.
            if (Mode == "mini" && Visible && !suspended && !settingsHidden && form != null && form.IsHandleCreated)
            {
                RECT nr = ReadOwnerRect();
                // f23/bug3: restore with the SAME absolute positioning FollowOwnerMove
                // uses. The old incremental `want.Offset(dx,dy)` was a second, competing
                // positioning scheme: after fast drags (or a stale lastOwnerRect while
                // hidden) it re-applied a delta that FollowOwnerMove had already folded
                // into the absolute rect, producing a one-frame jump / "inertia".
                if (miniOffsetSet && nr.R != 0 && nr.B != 0)
                {
                    var want = new Rectangle(nr.L + miniOwnerOffset.X, nr.T + miniOwnerOffset.Y,
                                             form.Width, form.Height);
                    MiniRect = ClampMini(want);
                }
                lastOwnerRect = nr;
                RefreshAreaFromBase();
                MiniRect = ClampMini(MiniRect);
                SettingsCut = ReadSettingsPanel();
                ApplyMiniRegion(form.Width, form.Height);
                if (axParked) RestoreRdpSurface();
                // f24: settingsHidden may have parked this window at 1% opacity
                // while the owner went away. Restore full opacity or the mini
                // comes back "invisible but alive".
                form.Opacity = 1;
                form.ShowInTaskbar = false;
                ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
                SetWindowPos(form.Handle, IntPtr.Zero, MiniRect.X, MiniRect.Y, MiniRect.Width, MiniRect.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                EnsureOverlay();
                RaiseMini();
                W_("mini restored (dsh owner visible)");
            }
        }
        catch { }
    }

    /// <summary>DSH 主窗被拖动时，小屏按同样的位移贴身走，不等 ui.json。</summary>
    static void FollowOwnerMove()
    {
        // f23/bug2: ownerAutoHidden is intentionally NOT a stop condition any more.
        // If the mini was auto-hidden we still track the owner and keep lastOwnerRect
        // fresh; otherwise a transient cover leaves the mini parked at a stale spot
        // forever and it never comes back on "quick left-right drag".
        // f24: while settings park the mini off-screen, do not SetWindowPos it
        // back on-screen. RestoreFromSettings re-bases from the owner on close.
        if (Mode != "mini" || !Visible || suspended || settingsHidden || animating) return;
        if (dshOwner == IntPtr.Zero || !IsWindow(dshOwner) || !IsWindowVisible(dshOwner) || IsIconic(dshOwner) || IsCloaked(dshOwner)) return;
        RECT r;
        if (!GetWindowRect(dshOwner, out r)) return;
        // Use the real HWND rect for the offset baseline. form.Left/Top are cached
        // WinForms values that lag SetWindowPos during a fast drag; deriving the
        // fixed offset from them baked a one-frame error into every later tick.
        RECT mr;
        bool mrOk = GetWindowRect(form.Handle, out mr) && mr.R != 0 && mr.B != 0;

        // handoff §new: absolute offset positioning. The OLD code accumulated
        // per-frame deltas (want.Offset(dx,dy)); when the 1ms WinForms timer was
        // starved during a fast drag, lastOwnerRect went stale and the mini
        // window lagged then jumped — "swinging outside DSH with delay".
        // Absolute positioning self-corrects: every tick derives the mini rect
        // from the CURRENT owner position, so a missed tick costs nothing.
        if (lastOwnerRect.R == 0 && lastOwnerRect.B == 0)
        {
            lastOwnerRect = r;
            var oc0 = OwnerClientRectNow();
            if (!oc0.IsEmpty) lastOwnerClientRect = oc0;
            if (!AreaBaseSet && !MiniArea.IsEmpty) RebaseArea(MiniArea, OwnerRectNow());
            // record the mini window's fixed offset from the DSH owner (real rect).
            // If the mini HWND rect is momentarily unavailable, fall back to the
            // cached bounds rather than baking a (0,0) offset that teleports it.
            int ml = mrOk ? mr.L : form.Left, mt = mrOk ? mr.T : form.Top;
            miniOwnerOffset = new Point(ml - r.L, mt - r.T);
            miniOffsetSet = true;
            return;
        }
        int dx = r.L - lastOwnerRect.L;
        int dy = r.T - lastOwnerRect.T;
        lastOwnerRect = r;
        // f75：右边框 resize 不会产生 dx/dy；检测 DSH 真实客户区尺寸变化，
        // 让活动区和小屏在新尺寸下立刻重建/夹紧，而不是等下一次拖顶栏。
        bool clientResized = false;
        var oc = OwnerClientRectNow();
        if (!oc.IsEmpty)
        {
            if (lastOwnerClientRect.IsEmpty) lastOwnerClientRect = oc;
            else if (Math.Abs(oc.Width - lastOwnerClientRect.Width) > 1
                  || Math.Abs(oc.Height - lastOwnerClientRect.Height) > 1)
            {
                clientResized = true;
                lastOwnerClientRect = oc;
            }
            else lastOwnerClientRect = oc;
        }
        if (dx == 0 && dy == 0 && !clientResized) return;
        if (dx != 0 || dy != 0) lastOwnerMoveTick = Environment.TickCount;
        try
        {
            // 活动区按「相对 DSH 的本地偏移」重算，绝不在这里再按前端 delta 平移一次。
            // f75：RefreshAreaFromBase 内部会按当前真实客户区重建活动区（resize 也生效）。
            RefreshAreaFromBase();
            Rectangle want;
            if (miniOffsetSet)
            {
                // absolute: owner NOW + the offset captured when following began
                want = new Rectangle(r.L + miniOwnerOffset.X, r.T + miniOwnerOffset.Y, form.Width, form.Height);
            }
            else
            {
                int ml = mrOk ? mr.L : form.Left, mt = mrOk ? mr.T : form.Top;
                int mw = mrOk ? mr.R - mr.L : form.Width, mh = mrOk ? mr.B - mr.T : form.Height;
                miniOwnerOffset = new Point(ml - r.L, mt - r.T);
                miniOffsetSet = true;
                want = new Rectangle(ml + dx, mt + dy, mw, mh);
            }
            var cr = ClampMini(want);
            MiniRect = cr;
            // f76：这里的 cr != want 只是 DSH 右边框/屏幕边界的临时夹紧，
            // 不能覆盖 miniOwnerOffset（用户原本想要的相对位置）。只移动窗口显示，
            // 等右边框拉宽、want 重新落在活动区内，小屏会自动回到原位。
            // 用户亲手拖动小屏时由 CommitMiniDrag() 更新 intended offset。
            SetWindowPos(form.Handle, IntPtr.Zero, cr.X, cr.Y, cr.Width, cr.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            // DSH 被快速拖动时，小屏位置可能晚一帧。窗口 Region 跟 DSH 客户区求交，
            // 这一帧宁可被裁掉一条边，也绝不跑到 DSH 外面去。
            if (clientResized || Environment.TickCount - lastRegionTick >= 16)
            {
                lastRegionTick = Environment.TickCount;
                ApplyMiniRegion(cr.Width, cr.Height);
            }
            if (overlay != null && overlay.Visible) overlay.Follow();
            // f54：小屏被 DSH 拖动时，光标层同帧贴身走
            FollowCursorLayer();
        }
        catch { }
    }

    static void EnsureOverlay()
    {
        try
        {
            // f24: no button layer on a mini that is hidden by the settings
            // dialog. SettingsOpenNow() cannot see the card while we are parked
            // off-screen, so gate on the explicit flag instead.
            if (Mode == "mini" && settingsHidden) { HideOverlay(); return; }
            SettingsCut = ReadSettingsPanel();
            bool settingsOpen = SettingsOpenNow();
            if (overlay == null || overlay.IsDisposed)
            {
                overlay = new MiniOverlay(form);
                if (!settingsOpen) overlay.Show();
            }
            if (!settingsOpen)
            {
                if (!overlay.Visible) overlay.Show();
                overlay.Area = MiniArea;
                overlay.Follow();
                W_("overlay on " + overlay.Bounds);
            }
            else HideOverlay();
        }
        catch (Exception e) { W_("overlay failed " + e.Message); }
    }

    static bool SettingsOpenNow()
    {
        if (form == null || !form.IsHandleCreated || SettingsCut.IsEmpty) return false;
        var mb = MiniScreenBounds();
        if (mb.IsEmpty) return false;
        return Rectangle.Intersect(mb, SettingsCut).Width > 0 &&
               Rectangle.Intersect(mb, SettingsCut).Height > 0;
    }

    /// <summary>
    /// 小屏第一次真正露面时，RDP 子会话往往还是黑的。先 1% 不透明度把窗口
    /// 摆好，等 PrintWindow 能抓到非黑画面再变 100%；设置开着时用户只会看到
    /// 设置右侧慢慢出现桌面，不会先闪一块黑屏。
    /// </summary>
    static void ShowMiniWindow()
    {
        if (form == null || !form.IsHandleCreated) return;
        // f41-fix: central mini SHOW path -- never reveal the mini while the
        // owner-gone hide is latched (RestoreAfterOwnerGone is the only legal way
        // back from that state).
        if (ownerGoneHidden) return;
        // f33 fix: 入口守卫 —— 设置面板开着（suspended.flag / settingsHidden）时
        // 小屏必须零可见：不显示、不揭示、不抬顶，直接回到 ParkForSettings 停靠态
        // （屏外 -4000 + 1% 不透明）。常规调用方（SyncVisibility /show、FinishMini、
        // RestorePrepared）已各自守卫，这里是兜底，还顺带关掉一个旧竞态窗口：
        // settingsHidden 标志要等第一次 SyncSuspend 轮询（约 40ms）才置位，期间
        // 任何 ShowMiniWindow 都会先揭示再停靠 —— 现在直接读 flag 文件，首帧即拦。
        // ax 的 parked 状态保持不变：关设置时 RestoreFromSettings 会
        // RestoreRdpSurface（f24/S3 恢复链不受影响）。
        // f41/功能B（P3-3）：PageFlag 与设置互斥同权 —— 用户此刻不在对话页时，
        // 任何 ShowMiniWindow 都必须直接回到停靠态，否则 /show、动画收尾这类硬门
        // 会把小屏重新揭示到插件页/自动化任务页上面（与 L1250/L1269/L1331 口径对齐）。
        if (Mode == "mini" && (settingsHidden || File.Exists(SuspendFlag) || File.Exists(PageFlag)))
        {
            settingsHidden = true;
            ParkForSettings(false);
            return;
        }
        // f24/S2: the mini may still be at the (-4000,-4000) parking spot (e.g.
        // the settings dialog closed while the dot/owner had it hidden). Put it
        // back on the stored mini rect before showing — MiniRect is authoritative.
        var parkedRect = MiniScreenBounds();
        if (parkedRect.IsEmpty || parkedRect.X < -1000 || parkedRect.Y < -1000)
        {
            SettingsCut = ReadSettingsPanel();
            var target = MiniRect.Width > 100
                ? MiniRect
                : new Rectangle(MiniArea.Right - MiniW - 12, MiniArea.Bottom - MiniH - 12, MiniW, MiniH);
            MiniRect = ClampMini(target);
            SetWindowPos(form.Handle, IntPtr.Zero, MiniRect.X, MiniRect.Y, MiniRect.Width, MiniRect.Height,
                         SWP_NOZORDER | SWP_NOACTIVATE);
        }
        SettingsCut = ReadSettingsPanel();
        ApplyMiniRegion(form.Width, form.Height);
        bool first = !miniReady;
        // f33 fix: 首显必须先把 1% 遮黑打上、再 ShowWindow。f32 是先 Opacity=1、
        // ShowWindow、之后才补 0.01 —— DWM 合成是异步的（vsync 驱动，不等应用泵
        // 消息），两次调用之间合成器完全可能抓到一帧「已显示 + 100% 不透明」的
        // 画面。f31 及之前无此问题（首显靠 HWND_BOTTOM 压底把窗口完全挡住）；
        // f32 删压底、改 1% 遮黑后这个竞态帧就露了出来：设置开着时它后面紧跟
        // ParkForSettings 挪屏外，正是用户看到的“打开了然后突然消失”。
        // 非首显分支（圆点显隐回摆、owner 恢复）内容已就绪，保持 1 → 显示。
        if (first) form.Opacity = 0.01; else form.Opacity = 1;
        if (first)
        {
            // RDP 的 ActiveX 表面是独立 HWND，父窗口的 Region 挖洞/压后都挡不住
            // 它先画出来的黑底；首帧阶段把控件本身挪到客户区外，露面前再摆回来。
            ParkRdpSurface();
            HideOverlay();
        }
        ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
        if (first)
        {
            // f32 fix: 首显阶段不再把宿主压到 HWND_BOTTOM（原来的 (IntPtr)1 压底）。
            // 宿主是 DSH 的 owned window（GWLP_HWNDPARENT，FinishMini/EnsureOwner 设置），
            // Windows 为维持 owned-above-owner 不变式，会在 owned 窗口被压底/复活时
            // 把 owner（DSH 主窗）拖到栈底来配对 —— z-order 探针 16:48:22 实证：
            // 首显 + 压底后栈序变成 WorkBuddy > 豆包 > 宿主 > DSH，DSH 从此被钉在
            // 最底层，任何新窗口/取消最小化都压到 DSH 上层（用户主诉）。
            // 改为全程 1% 不透明度遮黑（与 PreparedHidden / ParkForSettings 同一套
            // 手法，视觉上不可见）：窗口留在 DSH 上方但看不见，owner-group 的 z 序
            // 完全不被动。RDP 画出桌面后 TickMiniReveal 恢复 Opacity=1 并 RaiseMini
            // 抬顶，黑屏同样看不到；设置面板开着时 ParkForSettings 本来就是 0.01。
            // f33 fix: 遮黑已提前到 ShowWindow 之前打上（见上方 f33 fix 注释），
            // 这里不再重复降点，直接启动揭示。
            StartMiniReveal();
        }
        else
        {
            if (axParked) RestoreRdpSurface();
            if (SettingsOpenNow()) HideOverlay();
            else { EnsureOverlay(); if (overlay != null) { overlay.Show(); overlay.Follow(); } }
            RaiseMini();
        }
    }

    static bool axParked;
    static void ParkRdpSurface()
    {
        axParked = true;
        try
        {
            if (ax == null || !ax.IsHandleCreated) return;
            ax.Visible = true;
            SetWindowPos(ax.Handle, IntPtr.Zero, -4000, -4000,
                Math.Max(2, form.ClientSize.Width), Math.Max(2, form.ClientSize.Height),
                SWP_NOZORDER | SWP_NOACTIVATE);
            W_("ax parked");
        }
        catch (Exception e) { W_("ax park failed " + e.Message); }
    }

    static void RestoreRdpSurface()
    {
        if (!axParked) return;
        axParked = false;
        try
        {
            if (ax == null || !ax.IsHandleCreated) return;
            ax.Visible = true;
            ax.Bounds = new Rectangle(0, 0, Math.Max(2, form.ClientSize.Width), Math.Max(2, form.ClientSize.Height));
            ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
            ax.Invalidate();
            ax.Update();
            W_("ax restored");
        }
        catch (Exception e) { W_("ax restore failed " + e.Message); }
    }

    static void StartMiniReveal()
    {
        if (revealTimer == null)
        {
            revealTimer = new System.Windows.Forms.Timer();
            revealTimer.Interval = 100;
            revealTimer.Tick += TickMiniReveal;
        }
        revealTicks = 0;
        revealTimer.Start();
    }

    static void TickMiniReveal(object sender, EventArgs e)
    {
        if (form == null || !form.IsHandleCreated || !Visible)
        {
            revealTimer.Stop();
            return;
        }
        // f41-fix: the owner-gone hide already stopped this chain; a tick landing
        // afterwards would re-show the window the user must not see.
        if (ownerGoneHidden) { revealTimer.Stop(); return; }
        revealTicks++;
        bool ready = false;
        try
        {
            using (var snap = SnapshotOverlay.FromWindow(form.Handle, new Rectangle(0, 0, form.Width, form.Height)))
                ready = !snap.LooksBlank();
        }
        catch { }
        // 头 1.2 秒不管抓到什么都别抬出来：RDP 首帧可能是黑的，PrintWindow
        // 又可能读到旧缓冲；宁可让它在 DSH 后面多待一会儿。
        if (revealTicks < 12 || (!ready && revealTicks < 50)) return;
        revealTimer.Stop();
        miniReady = true;
        // f24/S3: keep the reveal timer alive while settings are open — it is the
        // ONLY path that restores the parked RDP surface, so this must run even
        // when settingsHidden. It restores the ax SURFACE only; it does not move
        // the parked window (-4000) and does not change its visibility.
        RestoreRdpSurface();
        if (!suspended && !ownerAutoHidden && !settingsHidden)
        {
            form.Opacity = 1;
            SettingsCut = ReadSettingsPanel();
            ApplyMiniRegion(form.Width, form.Height);
            if (SettingsOpenNow()) HideOverlay();
            else { EnsureOverlay(); if (overlay != null) { overlay.Show(); overlay.Follow(); } }
            RaiseMini();
            ActivateDshOwner();
        }
        W_("mini revealed ready=" + ready + " ticks=" + revealTicks);
    }

    static void HideOverlay()
    {
        try { if (overlay != null && overlay.Visible) overlay.Hide(); } catch { }
        // f54：光标覆盖层跟按钮层同一批隐藏（设置停靠 / 圆点隐藏 / 动画期 / 关窗）
        HideCursorLayer();
    }

    static Rectangle ComputeMiniRect(bool resetRect)
    {
        if (dshOwner == IntPtr.Zero) FindDshOwner();
        if (AreaBaseSet) RefreshAreaFromBase(); // f75：缩回小屏前先按当前 DSH 客户区重建活动区
        if (MiniArea.IsEmpty || !AreaLooksValid(MiniArea)) MiniArea = Rectangle.Inflate(Screen.PrimaryScreen.WorkingArea, -16, -16);
        // f25/C: 一次性标志——这次调用是否要尊重前端显式给的矩形。用完即清。
        bool explicitNow = explicitMiniRect;
        explicitMiniRect = false;
        // f25/C: 从大窗缩回小屏时，DSH 可能在大窗模式期间被拖动过。EnterBig 记下的
        // MiniRect 是「放大那一刻」的绝对屏幕坐标；大窗期间 FollowOwnerMove 首行就
        // return（Mode!=mini），这个绝对坐标不会跟着 DSH 走。若直接拿它复位，小屏
        // 会相对当前的 DSH 偏移「这一段左移量」（用户报的「往右偏」）。
        // 缩回时按「当前 DSH 位置 + 进入大窗前记下的相对偏移」重算，与 f23 的
        // FollowOwnerMove / RestoreFromSettings 同一套绝对坐标，保证相对位置守恒。
        // 没有可用的相对偏移时（例如从未显示过小屏就进了大窗），退回旧的 MiniRect。
        // 前端显式 reset 的矩形优先（explicitNow）：此时照旧用 MiniRect。
        if (Mode == "big" && miniOffsetSet && !explicitNow)
        {
            RECT o = ReadOwnerRect();
            if (o.R != 0 && o.B != 0)
            {
                MiniRect = new Rectangle(o.L + miniOwnerOffset.X, o.T + miniOwnerOffset.Y, MiniW, MiniH);
                // f25/建议2: 大窗期间前端 40ms syncArea 通常已把 MiniArea 跟着 owner 平移，
                // 但若那条路没跑（大窗期间前端未上报），MiniArea 还是拖 DSH 前的旧区域，
                // 这里直接 ClampMini 会被旧区域夹到错位。与 RestoreFromSettings（1076）同款：
                // 先按「当前 owner 位移」刷新一次活动区，再夹边。
                if (AreaBaseSet) RefreshAreaFromBase();
                // f76：这次是按 intended offset 算出的位置，FinishMini 若因 DSH 变窄
                // 而夹紧显示位置时不得把夹紧结果写回 offset。
                preserveIntendedOnFinishMini = true;
                return ClampMini(MiniRect);
            }
        }
        if (MiniRect.Width < 50 || MiniRect.Height < 50)
            MiniRect = new Rectangle(MiniArea.Right - MiniW - 12, MiniArea.Bottom - MiniH - 12, MiniW, MiniH);
        else
            MiniRect = new Rectangle(MiniRect.X, MiniRect.Y, MiniW, MiniH);
        Rectangle r = resetRect ? MiniRect : new Rectangle(form.Left, form.Top, MiniW, MiniH);
        if (r.Width < 100) r = new Rectangle(form.Left, form.Top, MiniW, MiniH);
        r = new Rectangle(r.X, r.Y, MiniW, MiniH);
        return ClampMini(r);
    }

    static void EnterMini(bool resetRect, bool animate = false)
    {
        // f27 fix 2: mode switch changes focus/visibility; drop any latched Alt/Win
        // whose key-up may never reach the hook, so the child cannot keep Alt held.
        ReleaseHeldKeys();
        if (form == null || !form.IsHandleCreated) { explicitMiniRect = false; return; }
        if (animating) { explicitMiniRect = false; return; }   // 动画进行中不许再来一次，否则两个动画叠加会“弹两下”
        // f54：模式切换 → 清空光标动画 + 丢弃旧坐标 + 重算比例（旧坐标不许残留）
        ResetCursorLayer();
        // f26: 标题栏卷帘还没收尾时又要缩回小屏：先停掉并还原快照层裁剪，下面的抓图/隐藏
        // 才不会被半裁的 Region 干扰（快照层随后由 AnimateSnapshot 的收尾统一 Dismiss）。
        StopTitleBarReveal(true);
        // f66：从这里到动画真正启动（AnimateSnapshot 里 animating=true）或直接返回为「切换准备期」，
        // 期间 form 可能已经 SW_HIDE、Mode 已经切成 mini，但 animating 仍为 false ——
        // follow/Poll 定时器一旦在这条缝里被 DoEvents 泵起来，MiniShowWatchdog 会误判小屏掉线并
        // 提前 ShowMiniWindow（= 视频里 mini 先闪出来、大窗快照再弹回来的根因）。switching 屏蔽之。
        switching = true;
        try
        {
        // f30 fix 1: a big window closed via X while MAXIMIZED must drop back to
        // the Normal state before any mini geometry is applied. Otherwise WinForms
        // keeps the stale Maximized state and FinishMini's SetClientSize /
        // SetWindowPos (and the next EnterBig's SetBounds) fight the maximize
        // state, so the restored mini/big window can land at wrong positions.
        // The restore fires a Move while Mode is still "big": the Move handler
        // then records the restored (pre-maximize) bounds as BigRect, which is
        // exactly the geometry we want to remember.
        if (form.WindowState != FormWindowState.Normal)
        {
            // f66：最大化状态再点 ✕ 缩回时，直接 WindowState=Normal 会把还原后的 Normal 大窗
            // 以 100% 不透明度闪 1 帧（视频 f419：先闪一帧带标题栏的窗口模式大窗，下一帧才消失）。
            // 同 animateFromBig 判定：确实要抓快照做缩小动画时先压成 Opacity=0 再还原；
            // 实测 PrintWindow(PW_RENDERFULLCONTENT) 对 Opacity=0 的已还原窗口仍能拍到内容。
            bool hideBeforeRestore = animate && Mode == "big" && Visible && !suspended && !animating;
            if (hideBeforeRestore) { try { form.Opacity = 0; } catch { } }
            // Setting Normal alone makes WinForms restore to the pre-maximize
            // bounds (RestoreBounds); no explicit SetBounds is needed here.
            form.WindowState = FormWindowState.Normal;
        }
        var target = ComputeMiniRect(resetRect);

        // 大窗缩回小屏也走快照：大窗的 RDP 内容在逐帧缩小时同样会闪白。
        SnapshotOverlay snapshot = null;
        Rectangle srcBig = Rectangle.Empty;
        Rectangle animCanvas = Rectangle.Empty;
        bool animateFromBig = animate && Mode == "big" && Visible && !suspended && !animating;
        if (animateFromBig)
        {
            try
            {
                srcBig = ax != null && ax.IsHandleCreated
                    ? ax.RectangleToScreen(ax.ClientRectangle)
                    : form.RectangleToScreen(form.ClientRectangle);
                // 同样往里收 1px，避免把大窗客户区边缘的白色控件底边带进快照。
                srcBig.Inflate(-1, -1);
                if (srcBig.Width > 2 && srcBig.Height > 2)
                {
                    // 先把快照抓下来；底图要等宿主隐藏后再抓，避免把大窗自己拍进背景。
                    // f64：动画画布只铺「大窗 ∪ 小屏」的包围盒，不再 Union(..., WorkingArea)。
                    // f69：画布只是逐像素 alpha 分层窗的透明底板（覆盖层只画移动中的快照帧，
                    // 帧以外完全透明），后面的 DSH/桌面保持实时清晰，不再发糊、不再出现矩形「框」。
                    animCanvas = Rectangle.Union(srcBig, target);
                    animCanvas.Inflate(4, 4);
                    animCanvas = Rectangle.Intersect(animCanvas, SystemInformation.VirtualScreen);
                    snapshot = CaptureRdp(srcBig);
                }
            }
            catch (Exception e)
            {
                W_("snapshot capture failed " + e.Message);
                if (snapshot != null) { snapshot.Dismiss(); snapshot = null; }
            }
        }

        if (animateFromBig)
        {
            if (snapshot != null)
            {
                // 大窗先一次性变成小屏（透明），动画只缩放这张大窗快照；
                // 宿主和 RDP 控件都不再逐帧改变尺寸。
                Rectangle from = srcBig;
                form.Opacity = 0;
                animRestoreHost = true;
                // 先真正藏起来再切边框，避免 Sizable→None 重建 HWND 时闪白色标题栏。
                ShowWindow(form.Handle, SW_HIDE);
                form.Update();
                FinishMini(target, true);
                form.Opacity = 0;
                ShowWindow(form.Handle, SW_HIDE);
                HideOverlay();
                // 宿主已经藏好，再抓整块画布底图；否则底图里会留下大窗残影。
                snapshot.PrepareForAnimation(animCanvas, srcBig, false, true);
                snapshot.SetFrameRect(srcBig, 0);
                Application.DoEvents();
                W_("mini animation " + from + " -> " + target + " (overlay-only)");
                AnimateSnapshot(snapshot, from, target, 320, () =>
                {
                    form.Opacity = 1;
                    miniReady = true;
                    ForceRdpLayout(target.Width, target.Height);
                    try { if (ax != null) { ax.Invalidate(); ax.Update(); } } catch { }
                    // f34 fix: f33 QA 遗留观察 2。动画期间设置面板刚打开、
                    // suspended.flag 已写入而 SyncSuspend 轮询还没跑时，settingsHidden
                    // 仍为 false，旧条件放行 ShowWindow —— 宿主在 1.0 不透明下被抬到
                    // 在屏的目标位，一帧之后 L2455 SyncSuspend 才停靠，DWM 异步合成
                    // 会抓到这帧「在屏+100%」。补读 flag 文件（f33 同款手法）：flag 在
                    // 就直接跳过揭示（宿主保持隐藏），紧接着的 SyncSuspend 会按
                    // ParkForSettings 停靠，中间不产生任何在屏帧。此刻宿主 HWND 仍是
                    // 动画前的 SW_HIDE 态，上面的 Opacity=1 不可见，无泄露。
                    bool settingsFlagNow = settingsHidden || File.Exists(SuspendFlag) || File.Exists(PageFlag);
                    // f41/功能B（P3-3）：PageFlag 与设置互斥同权 —— 不在对话页时，
                    // 大→小动画的收尾帧同样不许把小屏揭示到插件页/自动化页上面。
                    if (Visible && !suspended && !ownerAutoHidden && !settingsFlagNow)
                    {
                        ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
                        EnsureOverlay();
                        overlay.Show();
                        overlay.Follow();
                        RaiseMini();
                        ActivateDshOwner();
                    }
                    // 动画期间设置面板可能已经打开；等小屏落稳后再决定是否切 peek。
                    SyncSuspend();
                    W_("mini animation done " + form.Bounds);
                }, 0, 10);
                return;
            }

            form.MinimumSize = Size.Empty;
            try { form.Opacity = 1; } catch { }   // f66：hideBeforeRestore 压成 0 后走 fallback 要还原，否则动画看不见
            W_("mini animation " + form.Bounds + " -> " + target + " (fallback)");
            AnimateBounds(target, 260, () => FinishMini(target), null);
            return;
        }
        if (snapshot != null) snapshot.Dismiss();
        FinishMini(target);
        }
        finally { switching = false; }
    }

    static void FinishMini(Rectangle r, bool keepHidden = false)
    {
        Mode = "mini";
        // f64：大窗 + 设置开着时缩回小屏，suspended 会残留成 true 且再无机会清除。
        // mini 没有挂起态，进入 mini 的第一时间清掉，后面的显示判定才不会被挡死。
        suspended = false;
        // 小屏重新落位/从大窗缩回前，先读一次设置卡片；有就把洞提前挖好再 Show。
        SettingsCut = ReadSettingsPanel();
        DismissSettingsPeek(false);
        form.ShowInTaskbar = false;
        form.MinimumSize = Size.Empty;
        form.MaximizeBox = false;
        form.MinimizeBox = false;
        form.FormBorderStyle = FormBorderStyle.None;
        // 不要 WS_THICKFRAME：DWM 自己会按圆角偏好裁切；保留厚边框反而会出现白色 DWM 外框
        int st = GetWindowLong(form.Handle, -16);
        SetWindowLong(form.Handle, -16, st & ~WS_THICKFRAME);
        ApplyDwmFrame(true);
        ClearTopmost();
        int ex = GetWindowLong(form.Handle, GWL_EXSTYLE);
        SetWindowLong(form.Handle, GWL_EXSTYLE, (ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
        if (dshOwner != IntPtr.Zero) SetWindowLongPtr(form.Handle, GWLP_HWNDPARENT, dshOwner);
        MiniRect = r;
        form.ClientSize = new Size(r.Width, r.Height);
        SetWindowPos(form.Handle, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        ForceRdpLayout(r.Width, r.Height);
        try
        {
            ApplyMiniRegion(r.Width, r.Height);
        }
        catch { }
        lastOwnerRect = ReadOwnerRect();
        if (lastOwnerRect.R != 0)
        {
            // f76：大窗缩回时如果已经在用 intended offset，且刚才只是被临时夹紧，
            // 不要用夹紧后的 MiniRect 覆盖 offset（否则下一次拉宽仍停在窄位）。
            if (!preserveIntendedOnFinishMini || !miniOffsetSet)
            {
                miniOwnerOffset = new Point(MiniRect.X - lastOwnerRect.L, MiniRect.Y - lastOwnerRect.T);
                miniOffsetSet = true;
            }
        }
        preserveIntendedOnFinishMini = false;
        if (PreparedHidden)
        {
            form.Opacity = 0.01;
            form.ShowInTaskbar = false;
            ParkPrepared();
        }
        else if (Visible && !suspended && !ownerAutoHidden && !settingsHidden)
        {
            if (keepHidden)
            {
                form.Opacity = 0;
                HideOverlay();
            }
            else
            {
                // 第一次露面等 RDP 真正画出桌面再变不透明，避免设置旁边先闪一块黑屏。
                ShowMiniWindow();
                ActivateDshOwner();
            }
        }
        else
        {
            // f24: mode switches while a settings dialog is open must keep the
            // mini parked (never SW_HIDE an RDP host for a long time). The
            // SetWindowPos above already put the HWND at the target mini rect,
            // so capturing the restore rect here is correct.
            if (settingsHidden) ParkForSettings(true);
            else { ShowWindow(form.Handle, SW_HIDE); HideOverlay(); }
        }
        ApplyMiniRegion(r.Width, r.Height);
        ApplyDwmFrame(true);
        DisableDwmTransitions();
        ForceRdpLayout(r.Width, r.Height);
        SaveView();
        W_("mini " + r + " area=" + MiniArea);
    }

    /// <summary>
    /// 只动画快照层：宿主窗口已经一次摆到最终位置且不可见，RDP 控件全程不参与逐帧重排。
    /// 这是小屏↔大窗真正做到 60fps 的关键，窗口本身不再 SetWindowPos。
    /// </summary>
    static void AnimateSnapshot(SnapshotOverlay snap, Rectangle from, Rectangle to, int duration, Action done, int fromRadius = 0, int toRadius = 0)
    {
        if (snap == null) { if (done != null) done(); return; }
        if (animating) CancelAnimation();
        animating = true;
        animSnapshot = snap;
        animDone = done;
        animAxWasVisible = false;
        // 动画层一次铺满起点∪终点，之后每帧只改里面的绘制矩形。
        // 窗口本身不再移动，DWM 不会每帧重定位，画面就不会抖。
        // 画布已在 PrepareForAnimation 里一次铺满整个工作区；动画期间绝不能再改窗口大小，
        // 否则后面的桌面/窗口会从画布外露出来。
        if (!snap.Visible) snap.ShowNoActivate(form);
        snap.SetFrameRect(from, fromRadius);
        int len = Math.Max(80, duration);
        var clock = Stopwatch.StartNew();
        int frames = 0;
        animTimer = new System.Windows.Forms.Timer { Interval = 1 };
        animTimer.Tick += (s, e) =>
        {
            try
            {
                if (!animating || snap.IsDisposed) { CancelAnimation(); return; }
                double ms = clock.Elapsed.TotalMilliseconds;
                float p = (float)Math.Min(1.0, ms / len);
                float k = p * p * (3f - 2f * p);
                int x = from.X + (int)Math.Round((to.X - from.X) * k);
                int y = from.Y + (int)Math.Round((to.Y - from.Y) * k);
                int w = from.Width + (int)Math.Round((to.Width - from.Width) * k);
                int h = from.Height + (int)Math.Round((to.Height - from.Height) * k);
                var r = new Rectangle(x, y, Math.Max(2, w), Math.Max(2, h));
                frames++;
                // 只改画布里的绘制矩形；画布窗口位置/大小全程不动。
                int rad = fromRadius + (int)Math.Round((toRadius - fromRadius) * k);
                snap.SetFrameRect(r, rad);
                if (p >= 1f)
                {
                    var cb = animDone;
                    animDone = null;
                    animating = false;
                    if (animTimer != null) { animTimer.Stop(); animTimer.Dispose(); animTimer = null; }
                    animSnapshot = null;
                    W_("snap anim frames=" + frames + " ms=" + (int)clock.ElapsedMilliseconds);
                    try { if (cb != null) cb(); }
                    finally
                    {
                        animRestoreHost = false;
                        // f64：旧代码在动画结束后固定再盖 320ms 才撤快照层，用户看到的是一块
                        // 滞后于真实窗口的冻结残影。改为最短 120ms（给宿主/RDP 一帧时间），
                        // 若标题栏卷帘还在跑就等它收尾（每 60ms 复查，最长 600ms）。
                        var dismiss = new System.Windows.Forms.Timer { Interval = 60 };
                        int waited = 0;
                        dismiss.Tick += (s2, e2) =>
                        {
                            waited += 60;
                            bool revealing = titleRevealSnap == snap && titleRevealTimer != null;
                            if (revealing && waited < 600) return;
                            if (waited < 120) return;
                            dismiss.Stop();
                            dismiss.Dispose();
                            try { snap.Dismiss(); } catch { }
                        };
                        dismiss.Start();
                    }
                }
            }
            catch { CancelAnimation(); }
        };
        animTimer.Start();
    }

    /// <summary>
    /// 停掉标题栏卷帘，并把快照层的 Region 还原成整块画布（可选）。
    /// 被打断（CancelAnimation / 又一次 EnterBig / EnterMini）时一定要走这里，
    /// 否则裁剪状态会留在快照层上，看起来像"标题栏只剩一半"。
    /// </summary>
    static void StopTitleBarReveal(bool clearClip)
    {
        try
        {
            if (titleRevealTimer != null) { titleRevealTimer.Stop(); titleRevealTimer.Dispose(); titleRevealTimer = null; }
        }
        catch { }
        var snap = titleRevealSnap;
        titleRevealSnap = null;
        if (!clearClip || snap == null) return;
        try { if (!snap.IsDisposed) snap.ClearReveal(); } catch { }
    }

    /// <summary>
    /// f28 fix 3: the DWM "visible" window frame (excludes the ~7px invisible
    /// resize border on each side). The zoom snapshot was drawn at form.Bounds,
    /// i.e. 7px wider on each side than the real title bar, which is exactly the
    /// step the user saw where the white title bar met the rounded desktop.
    /// Falls back to form.Bounds when DWM cannot supply the frame.
    /// </summary>
    // f65：换算后的可见外框是否合理 —— 应比 form.Bounds 略小（不可见拖拽边框），且同心。
    // 任何一项超界说明 DPI 换算假设在这台机器上不成立，调用方会走自校准或退回 form.Bounds。
    static bool IsSaneFrame(Rectangle vis, Rectangle bounds)
    {
        if (vis.Width < 40 || vis.Height < 40) return false;
        double rw = vis.Width / (double)bounds.Width;
        double rh = vis.Height / (double)bounds.Height;
        int dx = Math.Abs((vis.X + vis.Width / 2) - (bounds.X + bounds.Width / 2));
        int dy = Math.Abs((vis.Y + vis.Height / 2) - (bounds.Y + bounds.Height / 2));
        return rw >= 0.80 && rw <= 1.06 && rh >= 0.78 && rh <= 1.08
            && dx <= Math.Max(10, bounds.Width / 10) && dy <= Math.Max(10, bounds.Height / 10);
    }

    static Rectangle VisibleFrame(Form f)
    {
        try
        {
            Rectangle bounds = f.Bounds;
            RECT fr;
            if (DwmGetRectAttr(f.Handle, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out fr, Marshal.SizeOf(typeof(RECT))) == 0
                && fr.R - fr.L >= 40 && fr.B - fr.T >= 40)
            {
                // f65：DWM 返回物理像素，而调用方（form.Bounds / animCanvas / 快照层 Bounds）
                // 全是 DPI 虚拟化后的逻辑像素。按 DpiFix.Scale 统一换算（适用于 125%/150%/
                // 175%/200% 等任意系统缩放）。
                Rectangle raw = Rectangle.FromLTRB(fr.L, fr.T, fr.R, fr.B);
                Rectangle vis = DpiFix.IsScaled ? DpiFix.ToLogical(raw) : raw;
                // f65 安全兜底（不依赖任何一台机器的实测）：可见外框按设计只比 form.Bounds
                // 每边小几像素（DWM 不可见拖拽边框）。如果某台机器、某种多屏缩放组合下换算
                // 结果依然离谱（尺寸差 >15% 或中心偏移 >10%），宁可退回逻辑坐标的 form.Bounds
                // —— 动画至多差几像素边框，绝不会再放大 1.5 倍飞到屏幕外。
                if (bounds.Width >= 40 && bounds.Height >= 40)
                {
                    bool sane = IsSaneFrame(vis, bounds);
                    if (!sane)
                    {
                        // 自校准兜底：万一某台机器上 DPI 探测失效（Scale=1.0 但 DWM 仍是物理像素），
                        // 直接用「DWM 原始宽度 ÷ form.Bounds 宽度」反推缩放比再试一次。
                        double inferred = raw.Width / (double)bounds.Width;
                        if (inferred >= 1.10 && inferred <= 3.05)
                        {
                            Rectangle vis2 = new Rectangle(
                                (int)Math.Round(raw.X / inferred), (int)Math.Round(raw.Y / inferred),
                                (int)Math.Round(raw.Width / inferred), (int)Math.Round(raw.Height / inferred));
                            if (IsSaneFrame(vis2, bounds))
                            {
                                W_("f65 VisibleFrame inferred scale=" + inferred.ToString("0.###") + " (dpi probe said " + DpiFix.Scale.ToString("0.###") + "/" + DpiFix.Source + ") raw=" + raw + " -> " + vis2);
                                DpiFix.Override(inferred, "inferred-by-frame:" + inferred.ToString("0.###"));
                                return vis2;
                            }
                        }
                    }
                    if (!sane)
                    {
                        W_("f65 VisibleFrame sanity fallback vis=" + vis + " bounds=" + bounds + " raw=" + raw + " scale=" + DpiFix.Scale.ToString("0.###") + " src=" + DpiFix.Source);
                        return bounds;
                    }
                }
                return vis;
            }
        }
        catch { }
        return f.Bounds;
    }

    /// <summary>
    /// 大窗快照动画结束后，把真实窗口的标题栏"卷帘式"摊开出现。
    /// <para>
    /// 时序：快照缩放（380ms）结束时宿主已经 Show 出来并且尺寸完全就位，但整块画布仍被
    /// 不透明快照层（TOPMOST）盖住，所以用户看不到任何变化；这里再用 140ms 把「标题栏那条
    /// 矩形」从快照层的窗口 Region 里逐帧排除，标题栏就从上沿往下平滑摊开。
    /// </para>
    /// <para>
    /// 为什么不用 form.Opacity / 窗口高度动画：DWM 非客户区不吃 Opacity（淡入无效）；
    /// 改窗口高度 = 改客户区高度 = RDP 每帧重排（闪白，见 §7.1）。这里改的是快照层的
    /// 裁剪区，宿主窗口的 bounds / 客户区 / RDP 控件尺寸一帧都没动。
    /// </para>
    /// 卷帘结束后 Region 停在「标题栏整条被排除」的最终态，**不要还原**：
    /// 一还原快照就把刚露出来的标题栏重新盖回去，等 AnimateSnapshot 的 320ms Dismiss 收尾。
    /// </summary>
    static void BeginTitleBarReveal(SnapshotOverlay snap)
    {
        try
        {
            if (snap == null || snap.IsDisposed) return;
            if (form == null || !form.IsHandleCreated || Mode != "big") return;
            if (!snap.Visible) return;
            // 用真实 HWND 矩形和真实客户区原点量非客户区高度（缓存值在大窗刚 SetBounds 后
            // 可能差一帧，宁可多量一次）。量边界时优先用 DWM 的「可见外框」
            // (DWMWA_EXTENDED_FRAME_BOUNDS)：GetWindowRect 对 Sizable 窗口会多出几像素
            // 不可见的拖拽边框，直接用会把卷帘起点放到可见标题栏上方，露出别的窗口。
            Rectangle wb = form.Bounds;
            int ncTop = 0;
            RECT fr;
            int frameHr = DwmGetRectAttr(form.Handle, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out fr, Marshal.SizeOf(typeof(RECT)));
            if (frameHr == 0 && fr.R - fr.L >= 40 && fr.B - fr.T >= 40)
            {
                // f65：DWM 的可见外框是物理像素，后续 ClientToScreen/SetRevealStrip 全是
                // 逻辑像素，先换算回逻辑坐标系再量标题栏高度（150% 缩放屏上不换算会把
                // 卷帘起点/宽度全算错）。
                Rectangle dwm = new Rectangle(fr.L, fr.T, fr.R - fr.L, fr.B - fr.T);
                wb = DpiFix.IsScaled ? DpiFix.ToLogical(dwm) : dwm;
            }
            else if (GetWindowRect(form.Handle, out fr) && fr.R != 0 && fr.B != 0)
            {
                // GetWindowRect 在 DPI 虚拟化下已是逻辑像素，直接使用。
                wb = new Rectangle(fr.L, fr.T, Math.Max(2, fr.R - fr.L), Math.Max(2, fr.B - fr.T));
            }
            var p0 = new POINT { X = 0, Y = 0 };
            if (ClientToScreen(form.Handle, ref p0)) ncTop = p0.Y - wb.Y;
            if (ncTop < 3)
            {
                try { ncTop = form.PointToScreen(Point.Empty).Y - form.Bounds.Y; } catch { }
            }
            // 没有非客户区（小屏/无边框）或量出来的值离谱（<3px 或超过窗口 1/3）就不做，
            // 直接沿用旧的"整块出现"，绝不会因为动画把放大功能弄坏。
            if (ncTop < 3 || ncTop > Math.Max(4, wb.Height / 3) || wb.Width < 40)
            {
                W_("title reveal skipped ncTop=" + ncTop + " wb=" + wb);
                return;
            }
            StopTitleBarReveal(true);
            titleRevealSnap = snap;
            // f27 fix 1b used form.Bounds here to avoid opaque snapshot strips beside
            // the revealed title bar. f28 fix 3: the snapshot frame itself is now drawn
            // at the DWM visible frame (wb), so the reveal strip must use that SAME
            // rectangle -- using form.Bounds again would reintroduce the 7px step at
            // the left/right corners. wb.Y / ncTop are unchanged, so the roll-down
            // still starts at the visible title-bar top (§18).
            Rectangle frameRect = wb;
            const int dur = 140;      // 380(缩放) + 140(卷帘) = 520ms 总时长上限
            int lastH = -1;
            var clock = Stopwatch.StartNew();
            var t = new System.Windows.Forms.Timer { Interval = 15 };
            titleRevealTimer = t;
            t.Tick += (s, e) =>
            {
                try
                {
                    if (titleRevealSnap != snap || snap.IsDisposed || !snap.Visible)
                    {
                        StopTitleBarReveal(false);
                        return;
                    }
                    double ms = clock.Elapsed.TotalMilliseconds;
                    float p = (float)Math.Min(1.0, ms / dur);
                    float k = p * p * (3f - 2f * p);          // smoothstep，与缩放动画同一曲线
                    int h = (int)Math.Round(ncTop * k);
                    if (h < 1) h = 1;                          // 第一帧就露 1px，不做"空等一帧"
                    if (h != lastH)                            // 高度没变就不重设 Region，省 SetWindowRgn
                    {
                        lastH = h;
                        snap.SetRevealStrip(new Rectangle(frameRect.X, wb.Y, frameRect.Width, h));
                    }
                    if (p >= 1f)
                    {
                        try
                        {
                            if (titleRevealTimer != null)
                            {
                                titleRevealTimer.Stop();
                                titleRevealTimer.Dispose();
                                titleRevealTimer = null;
                            }
                        }
                        catch { }
                        titleRevealSnap = null;
                        W_("title reveal done ncTop=" + ncTop + " wb=" + wb);
                    }
                }
                catch { StopTitleBarReveal(false); }
            };
            t.Start();
            W_("title reveal start ncTop=" + ncTop + " wb=" + wb);
        }
        catch (Exception e) { StopTitleBarReveal(false); W_("title reveal failed " + e.Message); }
    }

    static void AnimateBounds(Rectangle target, int duration, Action done, SnapshotOverlay snapshot = null)
    {
        CancelAnimation();
        if (form == null || !form.IsHandleCreated) { if (done != null) done(); return; }
        animFrom = form.Bounds;
        animTo = target;
        animStart = Environment.TickCount;
        animLen = Math.Max(80, duration);
        animDone = done;
        animSnapshot = snapshot;
        animAxWasVisible = snapshot != null && ax != null && ax.Visible;
        if (animAxWasVisible) ax.Visible = false;   // 不让 RDP 控件跟着每一帧重排；快照层负责显示
        animating = true;
        animTimer = new System.Windows.Forms.Timer { Interval = 1 };
        animTimer.Tick += (s, e) =>
        {
            try
            {
                if (!animating || form == null || !form.IsHandleCreated) { CancelAnimation(); return; }
                float p = Math.Min(1f, (Environment.TickCount - animStart) / (float)animLen);
                // smoothstep：起落都慢，中段快，比 ease-out 更像系统窗口的丝滑缩放
                float k = p * p * (3f - 2f * p);
                int x = animFrom.X + (int)Math.Round((animTo.X - animFrom.X) * k);
                int y = animFrom.Y + (int)Math.Round((animTo.Y - animFrom.Y) * k);
                int w = animFrom.Width + (int)Math.Round((animTo.Width - animFrom.Width) * k);
                int h = animFrom.Height + (int)Math.Round((animTo.Height - animFrom.Height) * k);
                SetWindowPos(form.Handle, IntPtr.Zero, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOCOPYBITS);
                if (animSnapshot != null) animSnapshot.Follow(form);
                if (overlay != null && overlay.Visible) overlay.Follow();
                if (p >= 1f)
                {
                    var cb = animDone;
                    animDone = null;
                    animating = false;
                    if (animTimer != null) { animTimer.Stop(); animTimer.Dispose(); animTimer = null; }
                    if (animAxWasVisible && ax != null) ax.Visible = true;
                    animAxWasVisible = false;
                    // 先让 FinishMini / BigRect 等最终布局落完，再揭开快照，避免最后一帧露出白色边框或空客户区。
                    if (cb != null) cb();
                    if (animSnapshot != null)
                    {
                        var snap = animSnapshot;
                        animSnapshot = null;
                        snap.Dismiss();
                    }
                }
            }
            catch { CancelAnimation(); }
        };
        animTimer.Start();
    }

    static void CancelAnimation()
    {
        // f26: 标题栏卷帘是独立计时器，必须先停掉并还原快照层裁剪，
        // 否则下一次动画会踩在"半裁"的快照层上（兜底，正常流程里它自己会收尾）。
        StopTitleBarReveal(true);
        try
        {
            if (animTimer != null) { animTimer.Stop(); animTimer.Dispose(); animTimer = null; }
        }
        catch { }
        animating = false;
        animDone = null;
        if (animAxWasVisible && ax != null) ax.Visible = true;
        animAxWasVisible = false;
        if (animRestoreHost)
        {
            try { if (form != null) form.Opacity = 1; } catch { }
            try { if (ax != null) ax.Visible = true; } catch { }
            animRestoreHost = false;
        }
        if (animSnapshot != null)
        {
            try { animSnapshot.Dismiss(); } catch { }
            animSnapshot = null;
        }
    }

    static Region BuildMiniRegion(int w, int h, Rectangle cut)
    {
        return BuildMiniRegion(w, h, cut, Rectangle.Empty);
    }

    static Region BuildMiniRegion(int w, int h, Rectangle cut, Rectangle clip)
    {
        var path = new GraphicsPath();
        int d = 20;
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(w - d, 0, d, d, 270, 90);
        path.AddArc(w - d, h - d, d, d, 0, 90);
        path.AddArc(0, h - d, d, d, 90, 90);
        path.CloseFigure();
        var region = new Region(path);
        path.Dispose();
        if (!clip.IsEmpty) region.Intersect(clip);
        if (!cut.IsEmpty) region.Exclude(cut);
        return region;
    }

    static void ApplyWindowRegion(IntPtr hwnd, Region region)
    {
        try
        {
            using (var g = Graphics.FromHwnd(hwnd))
            {
                IntPtr hr = region.GetHrgn(g);
                if (hr == IntPtr.Zero) return;
                if (SetWindowRgn(hwnd, hr, true) == 0) DeleteObject(hr);
            }
        }
        catch { }
    }

    /// <summary>
    /// 动画/peek 优先抓宿主窗口本身，而不是 RDP 子控件。
    /// PrintWindow(ax) 拿到的是 RDP 内部 1:1 缓冲区的左上角裁切（小屏 320×180 只能
    /// 拍到 1920 桌面的左上角），所以会“图标放大/桌面被裁掉”。抓整个窗体再裁客户区，
    /// 拿到的才是屏幕上真正看到的等比缩放画面；窗体被遮挡时 PrintWindow 也能拍。
    /// </summary>
    static SnapshotOverlay CaptureRdp(Rectangle screenFallback)
    {
        if (form != null && form.IsHandleCreated && form.Width > 2 && form.Height > 2)
        {
            try
            {
                var full = SnapshotOverlay.FromWindow(form.Handle, new Rectangle(0, 0, form.Width, form.Height));
                if (!full.LooksBlank())
                {
                    Point clientScreen = form.PointToScreen(Point.Empty);
                    var client = new Rectangle(clientScreen.X - form.Left, clientScreen.Y - form.Top,
                        Math.Max(2, form.ClientSize.Width), Math.Max(2, form.ClientSize.Height));
                    client.Intersect(new Rectangle(0, 0, form.Width, form.Height));
                    var cropped = full.Crop(client);
                    full.Dismiss();
                    if (cropped != null) return cropped;
                }
                else
                {
                    full.Dismiss();
                }
                W_("form capture blank; fallback to ax");
            }
            catch (Exception e) { W_("form capture failed " + e.Message); }
        }
        if (ax != null && ax.IsHandleCreated && ax.ClientSize.Width > 2 && ax.ClientSize.Height > 2)
        {
            try
            {
                var s = SnapshotOverlay.FromWindow(ax.Handle, ax.ClientRectangle);
                if (!s.LooksBlank()) return s;
                W_("rdp capture blank; fallback screen");
                s.Dismiss();
            }
            catch (Exception e) { W_("rdp capture failed " + e.Message); }
        }
        return SnapshotOverlay.FromScreen(screenFallback);
    }

    // ==================================================================
    // f41/功能C（T04）：子会话自动化 —— 命令消费 / 截屏落盘 / guestkey 部署
    //   链：index.js 的 vd_* 工具 → %TEMP%\vd\vd-cmd.json
    //      → Poll() → ProcessAutomationCmd() → dsvd_input 管道（一次连接多行）
    //      → guestkey.exe 在**子会话内** SendInput（用户真实桌面零影响）
    //      → %TEMP%\vd\vd-result.json（工具按 seq 匹配，4s 超时）
    //   管道协议（与 guestkey.cs 的 Handle() 分支一一对应，只加不改）：
    //     M nx ny / MC nx ny b / MD nx ny b / MU nx ny b / W nx ny d
    //     TX <utf8 文本> / KD vk / KU vk / PING
    //     KILLAPPS（f43，仅 OwnerExitWatchdog 4s 出口使用，带 KILLAPPS_DONE N 确认）
    //     EDGE（f59，问题C：子会话内启动 --user-data-dir=%LOCALAPPDATA%\EdgeVD 的 Edge）
    //     FIXEDGE（f60，连线后经 keyQueue 自动发一次：修子会话 Edge .lnk 参数 →
    //              手动点图标也走 EdgeVD 独立 profile；幂等、不新开管道）
    //   坐标：工具发「子会话像素」，宿主换算成 0~65535 归一化绝对值再下发。
    // ==================================================================

    /// <summary>
    /// 消费一条自动化命令。**UI 线程预算**：一轮最多碰一次管道（Connect 250ms 上限），
    /// 绝不 Sleep、绝不阻塞消息泵；无命令时只有一次 File.Exists。
    /// 幂等：seq &lt;= lastCmdSeq 直接忽略，绝不重复注入。
    /// </summary>
    static void ProcessAutomationCmd()
    {
        // 一条命令正在分轮投递 → 本轮只推进一批就返回（多击的间隔正是 200ms 轮询周期）
        if (pendingSeq != 0) { AdvancePending(); return; }

        string text;
        try
        {
            if (!File.Exists(CmdPath)) return;
            text = File.ReadAllText(CmdPath, Encoding.UTF8);
            if (text.Length == 0 || text.Length > 262144) { ConsumeAutomationCmd(0); return; }
        }
        catch { return; }

        long seq = GetLong(text, "seq", 0);
        // 幂等/防重放。顺带把「半截写 / seq 解析失败」的脏文件就地消费掉：否则它每轮
        // 都会被读到、每轮都命中这一行，不但永远常驻，还会遮住后面真正的新命令。
        if (seq <= lastCmdSeq) { ConsumeAutomationCmd(0); return; }
        lastCmdSeq = seq;                // 先占位：即使下面失败也不重放（重复点击是用户可见的错）

        string op = GetStr(text, "op", "");
        // 子会话桌面分辨率：W/H 在 Run() 里已解析成真实值（0 时跟随主屏边界）。
        int rw = W > 0 ? W : Screen.PrimaryScreen.Bounds.Width;
        int rh = H > 0 ? H : Screen.PrimaryScreen.Bounds.Height;

        // 一批 = 一次管道连接 = 一轮 Poll。多击拆成多批，其余命令一批发完。
        var batches = new System.Collections.Generic.List<string[]>();
        string err = "";

        switch (op)
        {
            case "cap":
            {
                // 截屏是宿主固有成本（PrintWindow + JPEG 编码，几十毫秒），一轮内直接完成，
                // 不碰管道：画面取不到和子会话输入代理无关，报 capture-failed 才准确。
                int capW, capH;
                bool okCap = CaptureRdpToFile(CapPath, out capW, out capH);
                // P1：w/h 是**图像**尺寸（小屏 320×180 缩略图），dw/dh 才是**桌面**分辨率。
                // 工具的坐标域一律用 dw/dh，否则按截图宽度换算会把目标点打到最左边 1/6。
                WriteAutomationResult(seq, op, okCap, okCap ? "" : "capture-failed", 0,
                    okCap ? CapPath : null, capW, capH, rw, rh);
                ConsumeAutomationCmd(seq);
                return;
            }

            case "move":
                batches.Add(new string[] { "M " + AbsCoord(GetInt(text, "x", 0), rw) + " " + AbsCoord(GetInt(text, "y", 0), rh) });
                // f54/视觉：只加一条动画通知（不动 batches 字节）。坐标必须是**原始像素**，
                // AbsCoord 的结果是 0~65535 归一化值，拿来画会跑到左上角一小块。
                CursorAnim.Move(GetInt(text, "x", 0), GetInt(text, "y", 0));
                break;

            case "click":
            {
                int nx = AbsCoord(GetInt(text, "x", 0), rw);
                int ny = AbsCoord(GetInt(text, "y", 0), rh);
                string button = GetStr(text, "button", "left").ToLowerInvariant();
                int b = button == "right" ? 1 : button == "middle" ? 2 : 0;
                int count = GetInt(text, "count", 1);
                if (button == "double") count = 2;
                if (count < 1) count = 1;
                if (count > 3) count = 3;
                // 每次点击一批：Windows 的双击判定有时间窗口，一轮一批（间隔 ~200ms）
                // 天然落在窗口内，比同一批里 0 间隔连发两条 MC 可靠得多。
                for (int i = 0; i < count; i++) batches.Add(new string[] { "MC " + nx + " " + ny + " " + b });
                // f54/视觉：点击点用**原始像素** (x,y)（不是归一化后的 nx/ny）；多击画多个独立涟漪
                CursorAnim.Click(GetInt(text, "x", 0), GetInt(text, "y", 0), b, count);
                break;
            }

            case "scroll":
            {
                int d = GetInt(text, "delta", 0);
                if (d == 0) d = 1;
                batches.Add(new string[] { "W " + AbsCoord(GetInt(text, "x", 0), rw) + " " + AbsCoord(GetInt(text, "y", 0), rh) + " " + d });
                // f54/视觉：滚动箭头（原始像素坐标；delta>0 向上）
                CursorAnim.Scroll(GetInt(text, "x", 0), GetInt(text, "y", 0), d);
                break;
            }

            case "drag":
            {
                // f79：vd_drag —— guestkey 的 DRAG 一次性完成 MD + 渐进 M + MU，
                // 宿主同时播放拖动轨迹/流动箭头/抓取圈/松手环，观感与真实拖动同步。
                int x1 = GetInt(text, "x1", 0), y1 = GetInt(text, "y1", 0);
                int x2 = GetInt(text, "x2", 0), y2 = GetInt(text, "y2", 0);
                string button = GetStr(text, "button", "left").ToLowerInvariant();
                int b = button == "right" ? 1 : button == "middle" ? 2 : 0;
                const int steps = 22;
                const int delay = 20;
                batches.Add(new string[] {
                    "DRAG " + AbsCoord(x1, rw) + " " + AbsCoord(y1, rh) + " " +
                    AbsCoord(x2, rw) + " " + AbsCoord(y2, rh) + " " + b + " " + steps + " " + delay
                });
                CursorAnim.Drag(x1, y1, x2, y2, b, steps * delay);
                break;
            }

            case "type":
            {
                string body = GetJsonStr(text, "text");
                if (body.Length == 0) { err = "empty-text"; break; }
                // 换行拆成 Enter（KD 13 / KU 13）。TX 行内不允许 \r\n：否则一条命令会被
                // ReadLine 切成两条，guestkey 只输入前半句。
                var one = new System.Collections.Generic.List<string>();
                string[] segs = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                for (int i = 0; i < segs.Length; i++)
                {
                    if (i > 0) { one.Add("KD 13"); one.Add("KU 13"); }
                    if (segs[i].Length > 0) one.Add("TX " + segs[i]);
                }
                if (one.Count > 0) batches.Add(one.ToArray());
                break;
            }

            case "hotkey":
            {
                var one = new System.Collections.Generic.List<string>();
                string keys = GetJsonStr(text, "keys");
                string hkErr;
                if (!BuildHotkeyLines(keys, one, out hkErr)) err = hkErr;
                else if (one.Count > 0) batches.Add(one.ToArray());
                break;
            }

            case "ping":
                batches.Add(new string[] { "PING" });
                break;

            case "edge":
                // f59/问题C：vd_open_edge → 一条 EDGE 行 → guestkey 在子会话内
                // Process.Start("msedge.exe", "--user-data-dir=<LOCALAPPDATA>\EdgeVD --no-first-run")。
                // 无参数、无坐标换算；走既有 PING 探活合并 + 回执链路（不新开管道）。
                // 注意：guestkey.cs 已改 → tag f59-edge → 子会话需重登一次才生效。
                batches.Add(new string[] { "EDGE" });
                break;

            default:
                err = "unknown-op:" + op;
                break;
        }

        if (err.Length != 0 || batches.Count == 0)
        {
            if (err.Length == 0) err = "empty-batch";
            WriteAutomationResult(seq, op, false, err, 0, null, 0, 0, 0, 0);
            ConsumeAutomationCmd(seq);
            return;
        }

        pendingLines = 0;
        foreach (string[] batch in batches) pendingLines += batch.Length;

        // 探活合并进同一条连接（首行 PING，guestkey 侧是无副作用空操作）。
        // 绝不能为探活另开连接：guestkey 是单实例服务端
        // （NamedPipeServerStream 实例数 1 + WaitForConnection），第二条连接只会排队阻塞 UI。
        if (op != "ping")
        {
            string[] first = batches[0];
            var merged = new string[first.Length + 1];
            merged[0] = "PING";
            Array.Copy(first, 0, merged, 1, first.Length);
            batches[0] = merged;
        }

        pendingSeq = seq;
        pendingOp = op;
        pendingBatches = batches;
        pendingIndex = 0;
        pendingAttempt = 0;
        pendingErr = "";
        AdvancePending();     // 本轮先发第一批；单批命令在这里就收尾了
    }

    /// <summary>
    /// 推进一批（一次连接 = 一批）。失败不 Sleep、不当场重试：留到下一轮（200ms 后），
    /// 连续 2 轮失败才判 guest-not-alive —— 既躲开 guestkey 重建 server 实例的瞬间，
    /// 也保证 UI 线程任何一轮最多只被一次 Connect 超时（250ms）占用。
    /// </summary>
    static void AdvancePending()
    {
        if (pendingSeq == 0) return;
        if (pendingIndex >= pendingBatches.Count) { FinishPending(); return; }

        string sendErr;
        if (SendGuestBatch(pendingBatches[pendingIndex], out sendErr))
        {
            pendingIndex++;
            pendingAttempt = 0;
            if (pendingIndex >= pendingBatches.Count) FinishPending();
            return;
        }

        pendingAttempt++;
        if (pendingAttempt >= 2) { pendingErr = sendErr; FinishPending(); }
    }

    /// <summary>收尾：写回执、消费命令文件、清空分轮投递状态。</summary>
    static void FinishPending()
    {
        long seq = pendingSeq;
        string op = pendingOp;
        WriteAutomationResult(seq, op, pendingErr.Length == 0, pendingErr, pendingLines, null, 0, 0, 0, 0);
        ConsumeAutomationCmd(seq);
        pendingSeq = 0;
        pendingOp = "";
        pendingBatches = new System.Collections.Generic.List<string[]>();
        pendingIndex = 0;
        pendingLines = 0;
        pendingAttempt = 0;
        pendingErr = "";
    }

    /// <summary>
    /// 消费掉已处理的命令文件。只在文件里还是刚处理的那条 seq 时删 —— 否则会把
    /// 两条命令紧挨着写入时「下一条」误删掉（工具侧就只能等超时）。
    /// </summary>
    static void ConsumeAutomationCmd(long seq)
    {
        try
        {
            if (!File.Exists(CmdPath)) return;
            long cur = GetLong(File.ReadAllText(CmdPath, Encoding.UTF8), "seq", -1);
            if (seq == 0 || cur == seq) File.Delete(CmdPath);
        }
        catch { }
    }

    /// <summary>
    /// 把一批命令行写进 dsvd_input 管道（一次连接多行；guestkey 的 ReadLine 循环逐行
    /// 执行到 EOF）。Connect 必须带超时：无参 Connect 会无限等，直接把 UI 线程钉死。
    /// 重试交给调用方（下一轮 Poll），本方法只做一次尝试。
    /// </summary>
    static bool SendGuestBatch(string[] lines, out string error)
    {
        error = "";
        if (lines == null || lines.Length == 0) { error = "empty-batch"; return false; }
        try
        {
            using (var pipe = new System.IO.Pipes.NamedPipeClientStream(".", "dsvd_input", System.IO.Pipes.PipeDirection.Out))
            {
                // guest 活着时握手是毫秒级；它没跑时最多占用 250ms（UI 线程单轮上限）。
                pipe.Connect(250);
                using (var sw = new StreamWriter(pipe, new UTF8Encoding(false)))
                {
                    foreach (string line in lines) sw.WriteLine(line);
                    sw.Flush();
                }
            }
            guestAlive = true;
            return true;
        }
        catch (Exception e)
        {
            guestAlive = false;
            error = "guest-not-alive";
            W_("automation pipe failed " + e.GetType().Name + " " + e.Message);
            return false;
        }
    }

    /// <summary>像素 → SendInput 的 0~65535 归一化绝对值（子会话单显示器，无需 VIRTUALDESK）。</summary>
    static int AbsCoord(int pixels, int span)
    {
        if (span < 2) span = 2;
        int v = (int)Math.Round(pixels * 65535.0 / (span - 1));
        if (v < 0) return 0;
        if (v > 65535) return 65535;
        return v;
    }

    /// <summary>combo 字符串 → KD 序列 + 逆序 KU 序列（例：ctrl+shift+esc）。</summary>
    static bool BuildHotkeyLines(string keys, System.Collections.Generic.List<string> lines, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(keys)) { error = "empty-hotkey"; return false; }
        string[] parts = keys.Split(new char[] { '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { error = "empty-hotkey"; return false; }
        var vks = new System.Collections.Generic.List<int>();
        foreach (string raw in parts)
        {
            int vk = VkFromName(raw);
            if (vk <= 0) { error = "unknown-key:" + raw; return false; }
            vks.Add(vk);
        }
        foreach (int vk in vks) lines.Add("KD " + vk);
        for (int i = vks.Count - 1; i >= 0; i--) lines.Add("KU " + vks[i]);   // 逆序抬起，防卡修饰键
        return true;
    }

    /// <summary>键名 → 虚拟键码。支持别名表 / 单字母数字 / F1~F24 / 0xNN / 十进制 vk。</summary>
    static int VkFromName(string name)
    {
        if (string.IsNullOrEmpty(name)) return 0;
        string s = name.Trim();
        if (VkMap.ContainsKey(s)) return VkMap[s];
        if (s.Length == 1)
        {
            char c = char.ToUpperInvariant(s[0]);
            if (c >= 'A' && c <= 'Z') return c;     // 'A'..'Z' 的码位就是 VK
            if (c >= '0' && c <= '9') return c;     // '0'..'9' 同理
        }
        if (s.Length >= 2 && (s[0] == 'f' || s[0] == 'F'))
        {
            int fn;
            if (int.TryParse(s.Substring(1), out fn) && fn >= 1 && fn <= 24) return 0x70 + fn - 1;
        }
        int vk;
        if (s.Length >= 3 && (s.StartsWith("0x") || s.StartsWith("0X")))
        {
            if (int.TryParse(s.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out vk) && vk > 0 && vk <= 0xFF) return vk;
        }
        if (int.TryParse(s, out vk) && vk > 0 && vk <= 0xFF) return vk;
        return 0;
    }

    static readonly System.Collections.Generic.Dictionary<string, int> VkMap =
        new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        { "ctrl", 0x11 }, { "control", 0x11 }, { "shift", 0x10 }, { "alt", 0x12 }, { "menu", 0x12 },
        { "win", 0x5B }, { "lwin", 0x5B }, { "rwin", 0x5C }, { "super", 0x5B }, { "meta", 0x5B },
        { "esc", 0x1B }, { "escape", 0x1B }, { "tab", 0x09 }, { "enter", 0x0D }, { "return", 0x0D },
        { "space", 0x20 }, { "backspace", 0x08 }, { "bksp", 0x08 }, { "bs", 0x08 },
        { "delete", 0x2E }, { "del", 0x2E }, { "insert", 0x2D }, { "ins", 0x2D },
        { "home", 0x24 }, { "end", 0x23 }, { "pageup", 0x21 }, { "pgup", 0x21 },
        { "pagedown", 0x22 }, { "pgdn", 0x22 }, { "pagedn", 0x22 },
        { "up", 0x26 }, { "down", 0x28 }, { "left", 0x25 }, { "right", 0x27 },
        { "arrowup", 0x26 }, { "arrowdown", 0x28 }, { "arrowleft", 0x25 }, { "arrowright", 0x27 },
        { "printscreen", 0x2C }, { "prtsc", 0x2C }, { "prtscr", 0x2C }, { "pause", 0x13 },
        { "capslock", 0x14 }, { "numlock", 0x90 }, { "scrolllock", 0x91 }, { "apps", 0x5D },
        { "contextmenu", 0x5D }, { "numenter", 0x0D }, { "multiply", 0x6A }, { "add", 0x6B },
        { "divide", 0x6F }, { "subtract", 0x6D }, { "decimal", 0x6E },
        { "-", 0xBD }, { "=", 0xBB }, { ",", 0xBC }, { ".", 0xBE }, { "/", 0xBF },
        { ";", 0xBA }, { "'", 0xDE }, { "[", 0xDB }, { "]", 0xDD }, { "\\", 0xDC }, { "`", 0xC0 },
    };

    /// <summary>
    /// 抓一张子会话画面存 JPEG（复用 CaptureRdp 的三级降级：PrintWindow(form) →
    /// PrintWindow(ax) → FromScreen；parked/被遮挡时 PrintWindow 依然有效）。
    /// </summary>
    static bool CaptureRdpToFile(string path, out int w, out int h)
    {
        w = 0; h = 0;
        SnapshotOverlay snap = null;
        try
        {
            // f41/功能C（P3-5 / R8）：ax 被 ParkRdpSurface 挪到 -4000（小屏还没揭示过 /
            // 被停靠）时，PrintWindow 只能拿到浅灰底或上一帧残影。与其把灰图当成功交给
            // AI（它会照着灰图瞎点），不如明确报 capture-failed。
            if (axParked || (Mode == "mini" && !miniReady))
            {
                W_("capture skipped: rdp surface parked (axParked=" + axParked + " miniReady=" + miniReady + " mode=" + Mode + ")");
                return false;
            }
            var rect = Screen.PrimaryScreen.Bounds;
            if (form != null && form.IsHandleCreated && form.Width > 2 && form.Height > 2)
                rect = new Rectangle(form.Left, form.Top, form.Width, form.Height);
            snap = CaptureRdp(rect);
            if (snap == null) return false;
            using (var bmp = snap.FrameCopy())
            {
                if (bmp == null) return false;
                w = bmp.Width;
                h = bmp.Height;
                SaveJpeg(bmp, path, 80L);
            }
            bool ok = File.Exists(path);
            W_("capture to file " + path + " " + w + "x" + h + " ok=" + ok);
            return ok;
        }
        catch (Exception e)
        {
            W_("capture to file failed " + e.GetType().Name + " " + e.Message);
            return false;
        }
        finally
        {
            if (snap != null) { try { snap.Dismiss(); } catch { } }
        }
    }

    /// <summary>存 JPEG（质量 80，工具只读文件路径，不传 base64 以免撑爆上下文）。</summary>
    static void SaveJpeg(Bitmap bmp, string path, long quality)
    {
        try
        {
            ImageCodecInfo jpg = null;
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
                if (codec.FormatID == ImageFormat.Jpeg.Guid) { jpg = codec; break; }
            if (jpg == null) { bmp.Save(path, ImageFormat.Jpeg); return; }
            using (var ps = new EncoderParameters(1))
            {
                ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(path, jpg, ps);
            }
        }
        catch (Exception e)
        {
            W_("jpeg save failed " + e.Message);
            try { bmp.Save(path, ImageFormat.Jpeg); } catch { }
        }
    }

    /// <summary>写工具侧回执（UTF-8 无 BOM；先写 .tmp 再替换，避免读到半截 JSON）。</summary>
    /// <param name="w">图像像素宽（cap 才有意义）。</param>
    /// <param name="h">图像像素高（cap 才有意义）。</param>
    /// <param name="dw">子会话**桌面**像素宽 —— vd_click/vd_move/vd_scroll 的坐标域。</param>
    /// <param name="dh">子会话**桌面**像素高 —— 同上。</param>
    static void WriteAutomationResult(long seq, string op, bool ok, string error, int n, string path, int w, int h, int dw, int dh)
    {
        string json = "{\"seq\":" + seq +
                      ",\"op\":\"" + JsonEscape(op) + "\"" +
                      ",\"ok\":" + (ok ? "true" : "false") +
                      ",\"n\":" + n +
                      ",\"error\":\"" + JsonEscape(error) + "\"" +
                      // w/h = 图像尺寸，dw/dh = 桌面分辨率。小屏只有 320×180 缩略图，
                      // 两者差 6 倍 —— 坐标必须按 dw/dh 解释（P1 修复）。
                      (path != null ? ",\"path\":\"" + JsonEscape(path) + "\",\"w\":" + w + ",\"h\":" + h +
                                      ",\"dw\":" + dw + ",\"dh\":" + dh : "") +
                      ",\"at\":\"" + DateTime.Now.ToString("HH:mm:ss.fff") + "\"}";
        if (ok) W_("automation " + op + " seq=" + seq + " ok n=" + n + (path != null ? " img=" + w + "x" + h + " desk=" + dw + "x" + dh : ""));
        else W_("automation " + op + " seq=" + seq + " FAILED " + error + " n=" + n);
        try
        {
            string tmp = ResultPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            try { if (File.Exists(ResultPath)) File.Delete(ResultPath); } catch { }
            File.Move(tmp, ResultPath);
        }
        catch (Exception e) { W_("automation result write failed " + e.Message); }
    }

    /// <summary>宽松取 long 字段（文件总线的既有风格：正则，不做严格 JSON 反序列化）。</summary>
    static long GetLong(string json, string key, long def)
    {
        Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?\\d{1,18})");
        long v;
        if (m.Success && long.TryParse(m.Groups[1].Value, out v)) return v;
        return def;
    }

    /// <summary>按 JSON 字符串语义取字段（处理 \" \\ \n \uXXXX 等转义；缺字段给空串）。</summary>
    static string GetJsonStr(string json, string key)
    {
        Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        return m.Success ? UnescapeJson(m.Groups[1].Value) : "";
    }

    static string UnescapeJson(string s)
    {
        if (s == null) return "";
        if (s.IndexOf('\\') < 0) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
            char e = s[++i];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'u':
                    {
                        int code;
                        if (i + 4 < s.Length &&
                            int.TryParse(s.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out code))
                        {
                            sb.Append((char)code);   // 代理对按码元逐个 append，UTF-16 天然正确
                            i += 4;
                        }
                        break;
                    }
                default: sb.Append(e); break;
            }
        }
        return sb.ToString();
    }

    static string JsonEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 把同目录的 guestkey.exe 部署/更新到 %APPDATA%\dsh-virtual-desktop\。
    /// 判据 = 版本戳文件（内容 = GuestKeyBuildTag）+ 长度 + 源文件更新时间，
    /// 任一不一致就覆盖（用户重编译 guestkey.cs 后，dsvd 一启动就带新版）。
    /// 注意：正在运行的 guestkey.exe 被系统锁定，复制会失败 —— 只在日志里说明
    /// 「子会话重新登录后生效」，宿主不跨会话杀进程（设计 §3.6 已知约束）。
    /// </summary>
    /// <summary>
    /// f71：通用解决「重装插件后弹窗仍在 / 子会话跑着老 guestkey」。
    /// 旧逻辑只看子会话里「有 guestkey 进程」就注销，没看版本；而且 f70 里
    /// 版本戳已是新版时直接 return，根本不调用本函数 —— 用户Uninstall/重装插件后
    /// 仍接回同一个旧子会话，里面是老 guestkey（无弹窗守卫），弹窗永远在。
    /// 现在：枚举所有 guestkey* 进程（含被改名成 guestkey.old-* 的），逐会话校验
    /// 「运行标记 guestkey.runtime.&lt;sid&gt; 的 BuildTag + PID」；老版本/无标记的
    /// 子会话直接注销重建。另：WTS 报告的子会话若没有健康的 guestkey 进程，
    /// 也注销重登一次，让 Startup 快捷方式重新拉起新版。
    /// </summary>
    static bool GuestKeySessionHealthy(int sid, System.Collections.Generic.HashSet<int> pids)
    {
        try
        {
            string marker = Path.Combine(Dir, "guestkey.runtime." + sid);
            if (!File.Exists(marker)) return false;
            string txt = File.ReadAllText(marker, Encoding.UTF8).Trim();
            string[] parts = txt.Split('|');
            if (parts.Length < 3) return false;
            if (parts[0] != GuestKeyBuildTag) return false;
            int markerPid, markerSid;
            if (!int.TryParse(parts[1], out markerPid)) return false;
            if (!int.TryParse(parts[2], out markerSid) || markerSid != sid) return false;
            return pids != null && pids.Contains(markerPid);
        }
        catch { return false; }
    }

    static bool LogoffStaleGuestKeySessions()
    {
        bool any = false;
        try
        {
            int mySid = Process.GetCurrentProcess().SessionId;
            var gkBySid = new System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<int>>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string pn = p.ProcessName;
                    if (!pn.StartsWith("guestkey", StringComparison.OrdinalIgnoreCase)) continue;
                    int sid = p.SessionId;
                    if (sid <= 0 || sid == mySid) continue;
                    System.Collections.Generic.HashSet<int> set;
                    if (!gkBySid.TryGetValue(sid, out set)) { set = new System.Collections.Generic.HashSet<int>(); gkBySid[sid] = set; }
                    set.Add(p.Id);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            var stale = new System.Collections.Generic.HashSet<int>();
            foreach (var kv in gkBySid)
            {
                if (!GuestKeySessionHealthy(kv.Key, kv.Value))
                {
                    W_("guestkey session " + kv.Key + " unhealthy (marker/build mismatch, pids=" + string.Join(",", new System.Collections.Generic.List<int>(kv.Value).ConvertAll(x => x.ToString()).ToArray()) + "), expected " + GuestKeyBuildTag);
                    stale.Add(kv.Key);
                }
            }
            uint childId = 0;
            try
            {
                if (WTSGetChildSessionId(out childId) && childId > 0 && childId != (uint)mySid)
                {
                    int cs = (int)childId;
                    if (!gkBySid.ContainsKey(cs))
                    {
                        W_("child session " + cs + " active but no guestkey process, will logoff to restart startup agent");
                        stale.Add(cs);
                    }
                }
            }
            catch { }

            foreach (int sid in stale)
            {
                IntPtr h = WTSOpenServer(null);
                bool ok = false;
                try { ok = WTSLogoffSession(h, sid, false); } catch { }
                int err = Marshal.GetLastWin32Error();
                try { WTSCloseServer(h); } catch { }
                W_("guestkey stale in session " + sid + " -> WTSLogoffSession " + (ok ? "ok" : ("failed " + err)));
                any = true;
            }
            if (any)
            {
                // f71：必须等整间旧会话真正注销完（所有进程退出），只等 guestkey 不够 ——
                // guestkey 先死，Explorer/会话还要 2~5 秒才拆完；此时马上 Connect 会连进
                // 正在注销的会话，几秒后 RDP 自己被踢断（ext=2 disconnected）。最多等 20s。
                int deadline = Environment.TickCount + 20000;
                while (Environment.TickCount < deadline)
                {
                    bool left = false;
                    foreach (var p in Process.GetProcesses())
                    {
                        try
                        {
                            int sid = p.SessionId;
                            if (sid != mySid && stale.Contains(sid)) { left = true; }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                        if (left) break;
                    }
                    if (!left) break;
                    Thread.Sleep(250);
                }
                foreach (int sid in stale)
                {
                    try { File.Delete(Path.Combine(Dir, "guestkey.runtime." + sid)); } catch { }
                }
            }
        }
        catch (Exception e) { W_("guestkey logoff stale sessions failed " + e.GetType().Name + " " + e.Message); }
        return any;
    }

    /// <summary>f71：确保子会话登录时一定会拉起 guestkey。
    /// 之前 BuildTag 注释里写「Startup 快捷方式」但插件源码从未创建过它 —— 只在本机
    /// 历史手工部署过。任何新用户/卸载重装后快捷方式缺失，guestkey 根本不会启动，
    /// 弹窗守卫自然不跑。这里每次宿主启动都创建/覆盖修复该 .lnk（目标固定为
    /// %APPDATA%\dsh-virtual-desktop\guestkey.exe），不依赖安装器/管理员权限。</summary>
    static void EnsureStartupShortcut()
    {
        try
        {
            string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrEmpty(startup)) return;
            Directory.CreateDirectory(startup);
            string lnk = Path.Combine(startup, "DSH输入代理.lnk");
            bool ok = false;
            string err = "";
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                if (t != null)
                {
                    object sh = Activator.CreateInstance(t);
                    object sc = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                    Type st = sc.GetType();
                    st.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { DeployedGuestKey });
                    st.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { DeployDir });
                    st.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { "DSH 虚拟桌面输入代理" });
                    st.InvokeMember("WindowStyle", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { 7 });
                    st.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                    ok = true;
                }
            }
            catch (Exception e1) { err = e1.GetType().Name + ": " + e1.Message; }
            W_("startup shortcut ensured: " + lnk + " -> " + DeployedGuestKey + (ok ? " (ok)" : (" (FAILED " + err + ")")));
            // f74：同时写 HKCU Run 项。实测 Run 项比 Startup 文件夹早约 2s 启动（仍受系统
            // 启动延迟影响，但更早），且 Startup 文件夹被清理/禁用时仍能拉起 guestkey；
            // 原 Startup 快捷方式保留兜底。guestkey 自带单实例互斥，两个入口不会重复跑。
            bool runOk = false;
            try
            {
                using (var rk = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Run", true))
                {
                    if (rk != null)
                    {
                        rk.SetValue("DSHVirtualDesktopGuestKey", "\"" + DeployedGuestKey + "\"", Microsoft.Win32.RegistryValueKind.String);
                        runOk = true;
                    }
                }
            }
            catch (Exception re) { W_("run key ensure failed: " + re.GetType().Name + ": " + re.Message); }
            W_("run key ensured: DSHVirtualDesktopGuestKey -> " + DeployedGuestKey + (runOk ? " (ok)" : " (FAILED)"));
            // f74：HKCU\Environment\UserInitMprLogonScript 是实测最早的用户级登录入口
            // （userinit 在 Explorer 启动同一瞬间拉起，比 Run 键早 6~20s）。实测直接填
            // guestkey.exe 路径时 userinit 不阻塞、Explorer 正常启动，guestkey 的
            // DIALOGGUARD 在 CrossDeviceResume 出现后约 0.1s 就绪，可在它失败弹框时
            // 立刻关掉。只在原有值为空（或本来就是 guestkey）时写入，不覆盖用户已有登录脚本。
            try
            {
                using (var ek = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", true))
                {
                    if (ek != null)
                    {
                        string cur = ek.GetValue("UserInitMprLogonScript") as string;
                        if (string.IsNullOrEmpty(cur))
                        {
                            ek.SetValue("UserInitMprLogonScript", DeployedGuestKey, Microsoft.Win32.RegistryValueKind.String);
                            W_("logon script ensured: UserInitMprLogonScript -> " + DeployedGuestKey + " (ok)");
                        }
                        else if (cur.IndexOf("guestkey.exe", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            ek.SetValue("UserInitMprLogonScript", DeployedGuestKey, Microsoft.Win32.RegistryValueKind.String);
                            W_("logon script ensured: UserInitMprLogonScript -> " + DeployedGuestKey + " (refreshed)");
                        }
                        else
                        {
                            W_("logon script occupied, keep existing: " + cur);
                        }
                    }
                }
            }
            catch (Exception le) { W_("logon script ensure failed: " + le.GetType().Name + ": " + le.Message); }
        }
        catch (Exception e) { W_("ensure startup shortcut failed " + e.GetType().Name + " " + e.Message); }
    }

    static void DeployGuestKey()
    {
        try
        {
            string src = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "guestkey.exe");
            if (!File.Exists(src))
            {
                W_("guestkey.exe missing next to dsvd.exe (" + src + ") - automation input disabled until build-fixes-f41.cmd is run");
                return;
            }
            Directory.CreateDirectory(DeployDir);
            EnsureStartupShortcut();
            string haveVer = "";
            try { if (File.Exists(GuestKeyVersionFile)) haveVer = File.ReadAllText(GuestKeyVersionFile, Encoding.UTF8).Trim(); } catch { }
            bool needCopy = !File.Exists(DeployedGuestKey) || haveVer != GuestKeyBuildTag;
            if (!needCopy)
            {
                try
                {
                    var a = new FileInfo(src);
                    var b = new FileInfo(DeployedGuestKey);
                    if (a.Length != b.Length || a.LastWriteTimeUtc > b.LastWriteTimeUtc) needCopy = true;
                }
                catch { needCopy = true; }
            }

            // f71：不管磁盘版本戳是否已是新版，都要检查「正在跑的 guestkey」是不是新版。
            // 之前 needCopy=false 直接 return，旧子会话里的老 guestkey 永远不会被换掉，
            // 卸载重装 DSH 插件也还是接回同一间旧会话 → CrossDeviceResume 弹窗一直在。
            // 现在用运行标记 guestkey.runtime.<sid> + 进程 PID 校验；不匹配就注销旧会话。
            bool staleLoggedOff = LogoffStaleGuestKeySessions();
            if (staleLoggedOff) needCopy = true; // 释放文件锁后强制重铺一次，防「版本戳新、镜像其实旧」的残留态
            if (!needCopy) { W_("guestkey up to date tag=" + GuestKeyBuildTag); ProbeGuestKeyVersion(); return; }

            // f70（通用自动升级，无需用户重装/逐台处理）：旧版 guestkey 还在子会话里跑时，
            // 镜像文件被锁 → 以前 File.Copy 失败后只写日志，旧会话永远跑老 guestkey，
            // 没有 DIALOGGUARD，弹窗一直留在虚拟桌面中央。删插件重装也没用——旧子会话还在。
            // 现在：先注销跑着旧 guestkey 的子会话（释放文件锁），再覆盖部署；下次 Connect
            // 会新建子会话，Startup 快捷方式自然拉起新版 guestkey。
            bool copied = false;
            string how = "";
            try
            {
                File.Copy(src, DeployedGuestKey, true);
                copied = true; how = "copy";
            }
            catch (Exception e1)
            {
                // 兜底：Windows 允许重命名正在运行的 exe（只是不能覆盖/删除），
                // 把旧镜像改名后把新文件放到原路径；旧进程随注销退出，下次登录用新文件。
                try
                {
                    if (File.Exists(DeployedGuestKey))
                    {
                        string old = DeployedGuestKey + ".old-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                        File.Move(DeployedGuestKey, old);
                    }
                    File.Copy(src, DeployedGuestKey, true);
                    copied = true; how = "rename-old-then-copy";
                }
                catch (Exception e2)
                {
                    W_("guestkey copy failed (" + e1.GetType().Name + ": " + e1.Message + "; fallback " + e2.GetType().Name + ": " + e2.Message + ") - old copy still in use");
                }
            }
            if (copied)
            {
                File.WriteAllText(GuestKeyVersionFile, GuestKeyBuildTag, new UTF8Encoding(false));
                W_("guestkey deployed to " + DeployedGuestKey + " tag=" + GuestKeyBuildTag + " (was '" + haveVer + "', " + how + ")");
            }
            else ProbeGuestKeyVersion();
        }
        catch (Exception e) { W_("guestkey deploy failed " + e.GetType().Name + " " + e.Message); }
    }

    /// <summary>
    /// 从 guestkey.log 的启动行判断子会话里跑的是不是带自动化命令的新版。
    /// f47 起「日志无 build 行」不再判旧版：build 行只在 guestkey 进程启动时写一次，
    /// 而 PING 每 3 秒写两行，几小时就把 8KB 读窗里的 build 行挤出去（真机 14:14
    /// 误报 "old version" 正是这个原因——guestkey 当时活着，随后的 TX/KD/KU 全部
    /// 成功）；日志 append/重建/进程重启的时序也会造成无 build 行。
    /// 只有「明确读到不同 tag」才告警要求子会话重登；无 build 行一律视为可用，
    /// 命令本身跑不跑得通由 PING / 回执判定。
    /// </summary>
    static void ProbeGuestKeyVersion()
    {
        try
        {
            string log = Path.Combine(Dir, "guestkey.log");
            if (!File.Exists(log)) { W_("guestkey log absent - the child session has not started the input agent yet"); return; }
            string tail = "";
            using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long len = fs.Length;
                long start = Math.Max(0, len - 8192);
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[(int)(len - start)];
                int read = fs.Read(buf, 0, buf.Length);
                tail = Encoding.UTF8.GetString(buf, 0, read);
            }
            int at = tail.LastIndexOf("guestkey build ", StringComparison.Ordinal);
            if (at < 0)
            {
                // f47: 无 build 行 ≠ 旧版（见函数注释）。放行，不再要求子会话重登。
                W_("guestkey build line not in log tail (evicted by PING lines or log rebuilt) - assume current; PING/commands will verify liveness");
                return;
            }
            string rest = tail.Substring(at);
            int nl = rest.IndexOfAny(new char[] { '\r', '\n' });
            string line = (nl > 0 ? rest.Substring(0, nl) : rest).Trim();
            if (line.IndexOf(GuestKeyBuildTag, StringComparison.Ordinal) >= 0) W_("guestkey fresh: " + line);
            else W_("guestkey old version (" + line + "), needs the child session to log in again");
        }
        catch (Exception e) { W_("guestkey probe failed " + e.Message); }
    }

    static void DismissSettingsPeek(bool restore = true)
    {
        var snap = settingsPeek;
        settingsPeek = null;
        settingsPeekKey = "";
        if (snap != null) { try { snap.Dismiss(); } catch { } }
        if (!restore) return;
        if (Mode == "mini" && Visible && !suspended && !ownerAutoHidden && !settingsHidden && form != null && form.IsHandleCreated)
        {
            ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
            ApplyMiniRegion(form.Width, form.Height);
            EnsureOverlay();
            RaiseMini();
        }
    }

    static Rectangle OwnerClientLocal()
    {
        try
        {
            if (dshOwner == IntPtr.Zero || form == null || !form.IsHandleCreated) return Rectangle.Empty;
            RECT r;
            if (!GetClientRect(dshOwner, out r)) return Rectangle.Empty;
            var p = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(dshOwner, ref p)) return Rectangle.Empty;
            int w = Math.Max(0, r.R - r.L), h = Math.Max(0, r.B - r.T);
            if (w < 2 || h < 2) return Rectangle.Empty;
            // f23/bug1: form.Left/Top are cached and lag SetWindowPos while DSH is
            // dragged. A stale clip origin shifts the region hole one frame away from
            // the real window edge -> a hard "white cut / stuck" strip beside the
            // settings card. Derive the local origin from the actual HWND rect.
            var mr = MiniScreenBounds();
            if (mr.IsEmpty) return Rectangle.Empty;
            return new Rectangle(p.X - mr.X, p.Y - mr.Y, w, h);
        }
        catch { return Rectangle.Empty; }
    }

    static Rectangle SettingsCutLocal()
    {
        try
        {
            if (SettingsCut.IsEmpty || form == null || !form.IsHandleCreated) return Rectangle.Empty;
            // f23/bug1: same real-position fix as OwnerClientLocal. PointToScreen(Point.Empty)
            // also goes through WinForms' cached client origin, so the hole could drift
            // away from the actual settings card during a drag / panel animation.
            var mr = MiniScreenBounds();
            if (mr.IsEmpty) return Rectangle.Empty;
            var cut = new Rectangle(SettingsCut.X - mr.X, SettingsCut.Y - mr.Y,
                SettingsCut.Width, SettingsCut.Height);
            cut.Intersect(new Rectangle(0, 0, Math.Max(2, mr.Width), Math.Max(2, mr.Height)));
            return cut;
        }
        catch { return Rectangle.Empty; }
    }

    /// <summary>
    /// 小屏的窗口 Region：圆角 + 裁到 DSH 客户区内 + 设置打开时从卡片处挖洞。
    /// 小屏本身始终是活的，不隐藏、不换静态切片；设置关掉只是把洞补回去。
    /// </summary>
    static void ApplyMiniRegion(int w, int h)
    {
        try
        {
            if (form == null || !form.IsHandleCreated || w < 2 || h < 2) return;
            var cut = SettingsCutLocal();
            var clip = OwnerClientLocal();
            // f34 fix: 小屏圆角毛刺的原理性根子 —— GDI Region 是二值硬边、无抗锯齿；
            // 只要窗口带着 Region，Win11 DWM 的系统圆角（ApplyDwmFrame 已设
            // DWMWA_WINDOW_CORNER_PREFERENCE=2，日志 dwm corner hr=0，自带抗锯齿）
            // 就被 Region 的硬裁边取而代之，圆角必然毛刺。场景拆解：
            //  1) 绝大多数时刻 cut 为空、clip 完整包含小屏（clip 只是“裁到 DSH 客户
            //     区”的保险，小屏本来就在 DSH 里面，Region 等价于纯圆角矩形）——
            //     这种场景不设 Region，并清掉历史 Region（含子窗口、overlay），
            //     让 DWM 系统圆角接管（半径约 8px、抗锯齿；用户只抱怨毛刺不抱怨
            //     半径）。FinishMini 注释「DWM 自己会按圆角偏好裁切」的设计本来
            //     就依赖 DWM 裁切，大窗（无 Region、pref=2）已实证可行。
            //  2) cut 非空（设置卡片遮挡）：挖洞语义完整保留，仍走 Region 路径。
            //     f24 之后设置开着时小屏被 ParkForSettings 停到屏外 -4000，带洞
            //     Region 只作用于不可见窗口；可见小屏永远无洞无 Region（问题消失）。
            //     §18「不要动 ApplyMiniRegion」指的是压底/挖洞机制语义，本改动
            //     不触碰挖洞算法本身（BuildMiniRegion 原样）。
            //  3) clip 真在裁（小屏探出 DSH 客户区，f23/f28 边缘场景）：保留旧
            //     Region 行为不变，不引入回归。
            bool clipNoop = clip.IsEmpty ||
                (clip.X <= 0 && clip.Y <= 0 && clip.X + clip.Width >= w && clip.Y + clip.Height >= h);
            if (cut.IsEmpty && clipNoop)
            {
                if (lastMiniRegionKey != "none")
                {
                    lastMiniRegionKey = "none";
                    SetWindowRgn(form.Handle, IntPtr.Zero, true);
                    ClearChildRegions();
                    if (overlay != null && !overlay.IsDisposed)
                    {
                        try { overlay.Region = null; } catch { }
                    }
                    W_("mini region cleared (dwm corner rounding)");
                }
                return;
            }
            string rk = form.Handle.ToInt64() + "|" + w + "x" + h + "|"
                + cut.X + "," + cut.Y + "," + cut.Width + "," + cut.Height + "|"
                + clip.X + "," + clip.Y + "," + clip.Width + "," + clip.Height + "|"
                + (overlay != null && !overlay.IsDisposed ? overlay.Handle.ToInt64().ToString() : "0");
            if (rk == lastMiniRegionKey) return;
            lastMiniRegionKey = rk;
            W_("mini region cut=" + cut + " clip=" + clip);
            using (var rp = BuildMiniRegion(w, h, cut, clip))
            {
                ApplyWindowRegion(form.Handle, rp);
                // 子窗口只做圆角，不做父窗口坐标系的挖洞；父子 Region 叠加时
                // 给子窗口套父坐标会切错位置，之前的大片黑块就是这么来的。
                EnumChildWindows(form.Handle, (ch, l) =>
                {
                    using (var childRegion = BuildMiniRegion(w, h, Rectangle.Empty))
                    {
                        ApplyWindowRegion(ch, childRegion);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            if (overlay != null && !overlay.IsDisposed)
            {
                using (var op = BuildMiniRegion(w, h, Rectangle.Empty))
                    overlay.Region = op.Clone();
            }
        }
        catch { }
    }

    static void ClearMiniCut()
    {
        if (SettingsCut.IsEmpty && LastCut.IsEmpty) return;
        SettingsCut = Rectangle.Empty;
        LastCut = Rectangle.Empty;
        LastCutKey = "";
        if (Mode == "mini" && form != null && form.IsHandleCreated) ApplyMiniRegion(form.Width, form.Height);
    }

    static void ClearChildRegions()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            EnumChildWindows(form.Handle, (h, l) =>
            {
                SetWindowRgn(h, IntPtr.Zero, true);
                return true;
            }, IntPtr.Zero);
        }
        catch { }
    }

    static void ApplyDwmFrame(bool mini)
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            var m = new MARGINS();
            if (mini) { m.l = m.r = m.t = m.b = 0; }
            int hrE = DwmExtendFrameIntoClientArea(form.Handle, ref m);
            int color = mini ? unchecked((int)0xFFFFFFFE) : unchecked((int)0xFFFFFFFF);
            int hrB = DwmSetWindowAttribute(form.Handle, 34, ref color, 4);
            int pref = mini ? 2 : 2; // DWMWCP_ROUND
            int hrC = DwmSetWindowAttribute(form.Handle, 33, ref pref, 4);
            W_("dwm frame mini=" + mini + " ext=" + hrE + " border=" + hrB + " corner=" + hrC);
        }
        catch { }
    }

    /// <summary>宿主自己做缩放动画，不要再叠一层 Windows 的最小化/还原动画。</summary>
    static void DisableDwmTransitions()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            int on = 1;
            DwmSetWindowAttribute(form.Handle, 3, ref on, 4); // DWMWA_TRANSITIONS_FORCEDISABLED
        }
        catch { }
    }

    /// <summary>
    /// 手动拉伸大窗时，RDP 控件要等下一帧才重绘；这段空白会露出白底，看起来就是白条乱闪。
    /// 拉伸一开始先抓当前画面盖在客户区上，窗口拉伸由这张图跟着缩放；松手后等 RDP 画好再揭开。
    /// </summary>
    static void BeginResizePreview()
    {
        if (form == null || !form.IsHandleCreated || Mode != "big" || animating || suspended || ax == null || !ax.IsHandleCreated) return;
        try
        {
            DisposeResizePreview();
            int w = Math.Max(2, ax.ClientSize.Width);
            int h = Math.Max(2, ax.ClientSize.Height);
            Bitmap bmp = null;
            // 先抓宿主窗体客户区；抓 ax 会拿到 RDP 内部 1:1 缓冲区的左上角裁切。
            try
            {
                using (var snap = CaptureRdp(ax.RectangleToScreen(ax.ClientRectangle)))
                    bmp = snap.FrameCopy();
            }
            catch { }
            if (bmp == null)
            {
                bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                using (var g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(ax.PointToScreen(Point.Empty), Point.Empty, new Size(w, h), CopyPixelOperation.SourceCopy);
            }
            resizeSnapshot = bmp;
            resizePreview = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.StretchImage,
                Image = bmp,
                BackColor = Color.Black,
                TabStop = false
            };
            form.Controls.Add(resizePreview);
            resizePreview.BringToFront();
            ax.Visible = false;
            W_("resize preview on " + w + "x" + h);
        }
        catch (Exception e)
        {
            W_("resize preview failed " + e.Message);
            DisposeResizePreview();
        }
    }

    static void EndResizePreview()
    {
        if (resizePreview == null) return;
        try
        {
            ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
            if (ax != null)
            {
                ax.Visible = true;
                ax.BringToFront();
                ax.Invalidate();
                ax.Update();
            }
        }
        catch { }
        // 多盖 220ms：RDP 重绘完成前绝不让白底露出来。
        if (resizeHideTimer != null) { resizeHideTimer.Stop(); resizeHideTimer.Dispose(); }
        resizeHideTimer = new System.Windows.Forms.Timer { Interval = 220 };
        resizeHideTimer.Tick += (s, e) =>
        {
            if (resizeHideTimer != null) { resizeHideTimer.Stop(); resizeHideTimer.Dispose(); resizeHideTimer = null; }
            DisposeResizePreview();
        };
        resizeHideTimer.Start();
    }

    static void DisposeResizePreview()
    {
        if (resizeHideTimer != null) { resizeHideTimer.Stop(); resizeHideTimer.Dispose(); resizeHideTimer = null; }
        try
        {
            if (resizePreview != null)
            {
                if (form != null) form.Controls.Remove(resizePreview);
                resizePreview.Dispose();
            }
        }
        catch { }
        resizePreview = null;
        try { if (resizeSnapshot != null) resizeSnapshot.Dispose(); } catch { }
        resizeSnapshot = null;
    }

    /// <summary>
    /// 让 RDP ActiveX 真正按新客户区重新排一次；大窗缩回小屏时只改窗体/控件窗口还不够，
    /// 内部 SmartSizing 偶尔不刷新，会显示左上角 1:1 裁切。这里显式改一次 Bounds 并触发 WM_SIZE。
    /// </summary>
    static int lastLayoutW, lastLayoutH;
    static void ForceRdpLayout(int w, int h)
    {
        try
        {
            if (ax == null || !ax.IsHandleCreated || w < 2 || h < 2) return;
            bool changed = (lastLayoutW != w || lastLayoutH != h || ax.Width != w || ax.Height != h);
            if (changed)
            {
                ax.Dock = DockStyle.None;
                ax.Bounds = new Rectangle(0, 0, w, h);
                ax.Dock = DockStyle.Fill;
                ax.PerformLayout();
                SetWindowPos(ax.Handle, IntPtr.Zero, 0, 0, w, h,
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            // RDP ActiveX 内部还有 UIContainer/IHWindow/OPWindow 等子窗，它们不会跟着
            // ax 自动缩。只缩 ax 会留下 1600×900 的大子窗，界面只显示左上角 1:1，
            // 看起来就是“图标被放大、桌面被裁掉”。这里把每个内部容器都压到客户区。
            bool childChanged = false;
            EnumChildWindows(form.Handle, (ch, l) =>
            {
                var sb = new StringBuilder(128);
                GetClassName(ch, sb, 128);
                string cn = sb.ToString();
                if (cn == "UIMainClass" || cn == "UIContainerClass" || cn == "IHWindowClass"
                    || cn == "OPContainerClass" || cn == "OPWindowClass")
                {
                    RECT r; GetWindowRect(ch, out r);
                    if (r.R - r.L != w || r.B - r.T != h)
                    {
                        SetWindowPos(ch, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
                        childChanged = true;
                    }
                }
                return true;
            }, IntPtr.Zero);
            lastLayoutW = w; lastLayoutH = h;
            if (axParked) ParkRdpSurface();
            if (changed || childChanged)
            {
                ax.Invalidate();
                ax.Update();
            }
        }
        catch (Exception e) { W_("rdp layout failed " + e.Message); }
    }

    static void ClearTopmost()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            SetWindowPos(form.Handle, (IntPtr)(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch { }
    }

    static void ApplyWindowIcon()
    {
        // f58：UseDshIcon=false ⇒ 空操作。这里是所有显示路径（Run / EnterBig / 动画回调 /
        // 隐藏-显示）统一收口的地方，所以只在这一处拦一道，就保证**任何路径**都不会
        // 把鲸鱼图标（dsh.ico）贴回宿主窗口：不设 form.Icon、不开 ShowIcon、不发
        // WM_SETICON（0x80 / ICON_SMALL|ICON_BIG）。方法保留成空操作（而不是删掉 6 处
        // 调用点）是为了最小改动 + 一行回滚；要恢复图标只改 UseDshIcon 一处。
        if (!UseDshIcon) return;
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            // f41-fix: the old code returned silently when appIcon was null, so a
            // failed load in Run() produced the default "no icon" look with zero
            // evidence in dsvd.log. Log it once (this method runs on several paths).
            if (appIcon == null)
            {
                if (!iconWarnLogged)
                {
                    iconWarnLogged = true;
                    W_("window icon load failed: appIcon==null (dsh.ico missing/unreadable?), taskbar keeps default/exe icon");
                }
                return;
            }
            form.Icon = appIcon;
            form.ShowIcon = true;
            SendMessage(form.Handle, 0x80, IntPtr.Zero, appIcon.Handle);   // WM_SETICON / ICON_SMALL
            SendMessage(form.Handle, 0x80, (IntPtr)1, appIcon.Handle);     // WM_SETICON / ICON_BIG
        }
        catch (Exception e)
        {
            // f41-fix: same idea as above -- never swallow the icon failure silently.
            if (!iconWarnLogged)
            {
                iconWarnLogged = true;
                W_("window icon apply failed: " + e.Message);
            }
        }
    }

    /// <summary>小屏是 DSH 的 owned window：显示后主动提到最前（不抢焦点），避免被 DSH 盖住。</summary>
    static void RaiseMini()
    {
        try
        {
            if (Mode != "mini" || !Visible || suspended || ownerAutoHidden || settingsHidden || form == null || !form.IsHandleCreated) return;
            // f23/bug1: use dshOwner itself as hWndInsertAfter so the mini sits
            // DIRECTLY above DSH — high enough not to be covered by DSH, low enough
            // not to become HWND_TOP over unrelated windows. The old code passed
            // GetWindow(dshOwner, GW_HWNDPREV) (the window already above DSH), which
            // pushed the mini one step higher than necessary on every raise.
            // NOTE: the settings card is a DOM modal INSIDE DSH, not a separate
            // HWND; "settings in front / mini behind" is achieved by the Region
            // hole in ApplyMiniRegion(), NOT by z-order. Never pass NULL/HWND_TOP.
            if (dshOwner == IntPtr.Zero || !IsWindow(dshOwner)) return;
            SetWindowPos(form.Handle, dshOwner, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            if (overlay != null && overlay.Visible) overlay.Follow();
        }
        catch { }
    }
    /// <summary>大窗显示/动画结束后必须真的抬到 DSH 前面，否则会被 DSH 盖住，用户看不到也点不到。
    /// f28 fix 2: activate=false (the mini→big path) raises the window in z-order
    /// but does NOT take foreground/keyboard focus. The user must click inside the
    /// big window to select it; the existing fg==form.Handle forwarding gate then
    /// starts working exactly as before. topmost/owner logic is untouched.
    /// </summary>
    static void RaiseBig(bool activate = true)
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            // f41-fix: central big SHOW path -- a raise during the owner-gone
            // debounce would bring the big window back for up to 4 seconds.
            if (ownerGoneHidden) return;
            ShowWindow(form.Handle, activate ? SW_SHOW : SW_SHOWNOACTIVATE);
            SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | 0x0040 | (activate ? 0u : SWP_NOACTIVATE));
            // f29 fix 2: a plain HWND_TOP + SWP_NOACTIVATE raise proved unreliable
            // here. The mini->big path used to leave the HWND parked at HWND_BOTTOM
            // (boot / first-reveal push; f32 removed those parks) and freshly
            // recreated (FormBorderStyle Sizable), and since f28 stopped calling
            // BringWindowToTop / SetForegroundWindow nothing actually re-banded the
            // window, so it stayed at the BOTTOM of the z-order ("below every
            // window"). Force the raise with the classic
            // no-activate trick: briefly HWND_TOPMOST, then back to HWND_NOTOPMOST.
            // This places the window at the TOP of the normal band without ever
            // taking foreground / keyboard focus, so f28's "enlarge must not
            // auto-select" behavior is fully preserved. There is no message pump
            // between the two calls, so the window never stays TOPMOST.
            if (!activate)
            {
                SetWindowPos(form.Handle, (IntPtr)(-1), 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(form.Handle, (IntPtr)(-2), 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            // BringWindowToTop / SetForegroundWindow / Activate all take focus.
            // Only do that on explicit restore paths, never on mini→big enlarge.
            if (activate)
            {
                BringWindowToTop(form.Handle);
                SetForegroundWindow(form.Handle);
                form.Activate();
            }
        }
        catch { }
    }

    /// <summary>f57/问题3（用户最新澄清）：窗口模式下「设置开着」和「设置没开」时，大窗的
    /// z 序 / 位置 / 任务栏状态必须**完全一样**——不压到 DSH 之后（f56 的 ParkBigBehindOwner）、
    /// 不抬到 DSH 之上（f53）、不 SW_HIDE（f52）。窗口本来在任务栏、怎么摆就怎么摆。
    /// 本函数只做两件与 z 序无关的兜底（原先 f56 的 ParkBigBehindOwner 里就有的两条）：
    ///   1) Opacity &lt; 0.9 → 1（f52/A6：防启动段 0.01 的 1% 幽灵、保 RDP 不断连）；
    ///   2) Visible 但被藏 → SW_SHOWNOACTIVATE（不激活、不写 z 序）。
    /// 保留：ownerGoneHidden 门（f41-fix）；full 模式同样只保可见/不透明。
    /// 已删除：所有 SetWindowPos / FindDshOwner / GetWindow 判定（大窗不再因设置改变层级）。</summary>
    static void EnsureBigVisibleInSettings()
    {
        try
        {
            if (form == null || !form.IsHandleCreated) return;
            // f41-fix：与 RaiseBig 同一道门 —— owner 消失的防抖窗口里不要把大窗拉回来。
            if (ownerGoneHidden) return;
            // f52/A6：启动段 form.Opacity=0.01 是无条件设的；big+设置开着重启宿主这条路径
            // 不走 RestorePrepared/EnterBig 的 parked 复位，必须在此复位，否则大窗 RDP 不断连
            // 了却停在 1% 不透明度上——用户依旧看不见窗口。
            if (form.Opacity < 0.9) form.Opacity = 1;
            // 兜底：万一之前某帧把窗藏了，这里确保它仍可见（不抢焦点、不改 z 序）。
            // 只在 Visible（用户想显示）时做，圆点隐藏语义的 SW_HIDE 不能被这里翻回来。
            if (Visible && !IsWindowVisible(form.Handle)) ShowWindow(form.Handle, SW_SHOWNOACTIVATE);
        }
        catch { }
    }

    /// <summary>大窗收起后，把 DSH 主窗重新拿回前台，避免焦点落回别的应用（例如豆包工作台）盖住界面。</summary>
    static void ActivateDshOwner()
    {
        try
        {
            if (dshOwner == IntPtr.Zero || !IsWindowVisible(dshOwner)) return;
            SetForegroundWindow(dshOwner);
        }
        catch { }
    }

    /// <summary>把键盘焦点交给 RDP 控件，Win 键才会进子会话而不是本机开始菜单。</summary>
    static void FocusRdp()
    {
        try
        {
            if (Mode != "big" || ax == null || !ax.IsHandleCreated) return;
            // f28 fix 2: never pull keyboard focus into the big window by itself.
            // After enlarge the host is only raised, not activated; focusing the
            // RDP control here would silently re-select it. When the user clicks
            // the window, WM_LBUTTONDOWN (FocusRdpFromMouse) / form.Activated call
            // this with the host already foreground, so this guard is transparent.
            if (GetForegroundWindow() != form.Handle) return;
            ax.Focus();
            IntPtr input = FindWindowEx(ax.Handle, IntPtr.Zero, "UIMainClass", null);
            if (input == IntPtr.Zero) input = FindWindowEx(ax.Handle, IntPtr.Zero, "IHWindowClass", null);
            SetFocus(input != IntPtr.Zero ? input : ax.Handle);
        }
        catch { }
    }

    public static void FocusRdpFromMouse() { FocusRdp(); }

    static void EnterBig(bool animate = false)
    {
        // f27 fix 2: mode switch changes focus/visibility; drop any latched Alt/Win
        // whose key-up may never reach the hook, so the child cannot keep Alt held.
        ReleaseHeldKeys();
        // f57：一次性只读基线（只在第一次进 big 时打一行，绝不刷屏）——见 LogEdgeStateOnce。
        LogEdgeStateOnce("enter-big");
        if (animating) return;   // 两个方向同时触发时只认第一下
        // f54：模式切换 → 清空光标动画 + 丢弃旧坐标 + 重算比例（旧坐标不许残留）
        ResetCursorLayer();
        // f26: 标题栏卷帘是独立于 animating 的收尾计时器；这里先兜底收掉，
        // 避免上一轮卷帘的裁剪留在快照层上。
        StopTitleBarReveal(true);
        // f66：同 EnterMini——下面 HideOverlay()/DoEvents() 与 SetBounds 的准备期里
        // animating 仍为 false，follow/Poll 被泵起来会提前做判定/停靠，这里整段屏蔽。
        switching = true;
        try
        {
        // f30 fix 1: defensive — the big window is always used in the Normal
        // state. If a stale Maximized state ever reaches this entry (e.g. the
        // X-while-maximized path), drop it back BEFORE "from"/target geometry
        // and FormBorderStyle changes are computed, otherwise SetBounds below
        // would fight the maximize state and the window would land off-target.
        if (form.WindowState != FormWindowState.Normal)
            form.WindowState = FormWindowState.Normal;
        // f24/S1: a parked mini sits at (-4000,-4000) with 1% opacity. If we
        // animated from there, the snapshot would be black and animCanvas would
        // union the off-screen rect with the work area (a ~120MB canvas). Also
        // settingsHidden is owned by the SyncSuspend mini branch — do NOT touch
        // it here (a DoEvents inside the animation can re-park).
        bool parked = form.Opacity < 0.9 || MiniScreenBounds().X < -1000;
        if (parked) form.Opacity = 1;
        if (axParked) RestoreRdpSurface();
        bool fromMini = Mode == "mini";
        if (fromMini && Visible && !parked)
        {
            MiniRect = form.Bounds;   // 记住放大前小屏停在哪，叉回来还在那
            // f25/C: 同时把「小屏相对 DSH 的偏移」在这一刻画准，缩回时按 owner+offset
            // 重算（见 ComputeMiniRect）。大窗期间 FollowOwnerMove 不跑，只有这里记下的
            // 相对偏移是可靠的；用真实 HWND rect 而不是缓存的 form.Left，避免一帧误差。
            RECT o = ReadOwnerRect();
            RECT mr;
            if (o.R != 0 && o.B != 0 && GetWindowRect(form.Handle, out mr) && mr.R != 0 && mr.B != 0)
            {
                miniOwnerOffset = new Point(mr.L - o.L, mr.T - o.T);
                miniOffsetSet = true;
            }
        }
        Rectangle from = form.Bounds;

        // 小屏放大时，RDP ActiveX 会跟着每一帧 resize 重绘，白底会闪成一片。
        // 先抓一张当前小屏画面，用独立的分层窗口盖住客户区做缩放动画，结束再揭开。
        SnapshotOverlay snapshot = null;
        Rectangle animCanvas = Rectangle.Empty;
        bool animateFromMini = animate && fromMini && Visible && !suspended && !animating;
        // f24/S1: never snapshot-animate from the parked spot (black frame +
        // huge canvas). A parked mini just switches without the zoom animation.
        animateFromMini &= !parked;
        if (animateFromMini)
        {
            try
            {
                // 先收掉小屏上的 ✕ / ⤢ 按钮，否则抓图会把它们也拍进快照，放大时变成两个巨大图标。
                HideOverlay();
                Application.DoEvents();
                Rectangle src = form.RectangleToScreen(form.ClientRectangle);
                // 小屏有 1px 圆角/控件边缘，直接抓整块 client 会把 DSH 的白色边线一起拍进去，
                // 放大后变成一圈白线。往里收 1px 再抓，边缘只留桌面像素。
                src.Inflate(-1, -1);
                if (src.Width > 2 && src.Height > 2)
                {
                    // 小屏的 RDP 画面经过缩放/硬件合成，CopyFromScreen 会抓到未缩放的 1:1
                    // 左上角裁切；抓宿主窗口本身才能得到小屏上真正看到的整张桌面。
                    // f64：动画画布在拿到终点 to 之后再算（只取 from∪to 的包围盒）。
                    snapshot = CaptureRdp(src);
                }
            }
            catch (Exception e)
            {
                W_("snapshot capture failed " + e.Message);
                if (snapshot != null) { snapshot.Dismiss(); snapshot = null; }
            }
        }

        // 关键：在改 FormBorderStyle / 位置之前就把宿主透明掉。
        // 之前先切边框再透明，切换的一瞬间会露出白色标题栏或 RDP 旧画面，看起来像“弹了两次”。
        bool hideHostForAnim = animateFromMini && snapshot != null;
        if (hideHostForAnim)
        {
            form.Opacity = 0;
            animRestoreHost = true;
            // 切 FormBorderStyle 会重建 HWND；如果此时窗口还 Show 着，新 HWND 会先以不透明状态
            // 闪一下白色标题栏。先真的藏起来，等边框/位置都摆好、Opacity=0 后再 Show。
            ShowWindow(form.Handle, SW_HIDE);
            form.Update();
        }

        Mode = "big";
        DismissSettingsPeek(false);
        LastCutKey = "";
        SettingsCut = Rectangle.Empty;
        try { form.Region = null; } catch { }
        ClearChildRegions();
        HideOverlay();
        try { SetWindowLongPtr(form.Handle, GWLP_HWNDPARENT, IntPtr.Zero); } catch { }
        int ex = GetWindowLong(form.Handle, GWL_EXSTYLE);
        SetWindowLong(form.Handle, GWL_EXSTYLE, (ex | WS_EX_APPWINDOW) & ~(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
        form.ShowInTaskbar = true;
        form.MinimumSize = Size.Empty;
        form.MaximizeBox = true;
        form.MinimizeBox = true;
        // Sizable 才允许用户自由拉伸；RDP 用 SmartSizing 跟随客户区缩放。
        form.FormBorderStyle = FormBorderStyle.Sizable;
        ApplyDwmFrame(false);
        DisableDwmTransitions();
        if (titleHook != null) titleHook.AssignHandle(form.Handle);
        ClearTopmost();
        form.ShowIcon = UseDshIcon;   // f58：false ⇒ 标题栏/任务栏/任务管理器都不再带鲸鱼图标
        ApplyWindowIcon();

        // FormBorderStyle 切 Sizable 会重建 HWND，WinForms 会把窗口重新 Show 出来。
        // 只在切边框前 SW_HIDE 不够：新 HWND 的 DWM 非客户区（白色标题栏）不吃 Opacity=0，
        // 动画期间会一直挂在快照上方，看起来就是“几道白东西乱闪”。所有边框/位置设置完后
        // 必须再藏一次，整个动画只留快照层，结束回调里再 Show。
        if (hideHostForAnim)
        {
            ShowWindow(form.Handle, SW_HIDE);
            form.Update();
        }

        Rectangle target;
        var work = Screen.PrimaryScreen.WorkingArea;
        // 窗口模式默认给一块 640×360 客户区（16:9，1920 桌面的 1/3 缩放），
        // 窗口不大，也不会让远端桌面重新排图标；用户拉伸后记住这次外框大小和位置。
        bool reuse = bigRectUser && !BigRect.IsEmpty
            && BigRect.Width >= 480 && BigRect.Height >= 300
            && BigRect.Width <= work.Width && BigRect.Height <= work.Height;
        if (WindowMode != "full" && !reuse)
        {
            // 默认大窗：客户区严格 16:9（640×360），整窗多出来的只是标题栏和边框。
            // 远端 1920×1080 等比缩放，图标位置和本机桌面一致。
            form.ClientSize = new Size(640, 360);
            target = new Rectangle(work.Left + (work.Width - form.Width) / 2,
                                   work.Top + (work.Height - form.Height) / 2,
                                   form.Width, form.Height);
        }
        else
        {
            int outerW = WindowMode == "full" ? work.Width : BigRect.Width;
            int outerH = WindowMode == "full" ? work.Height : BigRect.Height;
            outerW = Math.Max(480, Math.Min(outerW, work.Width));
            outerH = Math.Max(300, Math.Min(outerH, work.Height));
            form.Size = new Size(outerW, outerH);
            target = (WindowMode == "full") ? work : BigRect;
        }
        if (animateFromMini && !suspended && !animating)
        {
            if (snapshot != null)
            {
                // 关键：真正的窗口一次就摆到最终大窗位置，动画期间只动快照层。
                // 这样 RDP 控件/窗体不会每帧重排，动画才能稳定跑满帧。
                form.Opacity = 0;
                animRestoreHost = true;
                form.SetBounds(target.X, target.Y, target.Width, target.Height);
                form.Opacity = 0;
                // FormBorderStyle 切 Sizable 时 WinForms 会重建 HWND，并可能把窗口重新 Show 出来；
                // 这里再藏一次，保证整个 380ms 动画期间只有快照层可见，没有标题栏和 RDP 旧画面。
                ShowWindow(form.Handle, SW_HIDE);
                ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
                // f28 fix 3: end the zoom on the DWM VISIBLE frame, not form.Bounds.
                // form.Bounds includes ~7px of invisible resize border per side, so
                // the snapshot desktop ended up 7px wider than the real title bar:
                // the two outlines did not meet at the four corners. The host bounds
                // / client / RDP are still never touched -- only the snapshot draw rect.
                Rectangle to = VisibleFrame(form);
                if (to.Width < 2 || to.Height < 2) to = target;
                // f64：动画画布只铺「起点 ∪ 终点」的包围盒，不再 Union(..., WorkingArea)。
                // f69：不再抓整块屏幕底图铺不透明 backdrop（DPI-unaware 进程在 150% 缩放下
                // 底图被二次重采样发糊，canvas 边界就是用户看到的矩形「框」）。覆盖层改为
                // 逐像素 alpha 分层窗，只画缩放中的快照帧，帧以外完全透明，后面屏幕零改动。
                animCanvas = Rectangle.Union(from, to);
                animCanvas.Inflate(4, 4);
                animCanvas = Rectangle.Intersect(animCanvas, SystemInformation.VirtualScreen);
                // 宿主已隐藏，抓底图；整块画布不透明，动画期间不会再从透明边缘闪白。
                snapshot.PrepareForAnimation(animCanvas, from, false, true);
                snapshot.SetFrameRect(from, 10);
                Application.DoEvents();
                // 快照必须盖住整块外框（含标题栏/边框），不能只盖客户区：
                // 否则动画结束宿主 Show 出来时，白色标题栏会从快照上沿露出来，就是那几道白闪。
                ApplyWindowIcon();
                W_("big animation " + from + " -> " + to + " (overlay-only)");
                AnimateSnapshot(snapshot, from, to, 380, () =>
                {
                    form.Opacity = 1;
                    // f28 fix 2: raise without activating (see RaiseBig).
                    RaiseBig(false);
                    ForceRdpLayout(form.ClientSize.Width, form.ClientSize.Height);
                    DisableDwmTransitions();
                    try { if (ax != null) { ax.Invalidate(); ax.Update(); } } catch { }
                    form.MinimumSize = new Size(480, 300);
                    BigRect = form.Bounds;
                    FocusRdp();
                    ApplyWindowIcon();
                    // f26: 标题栏不能跟着真实窗口在这一帧"啪"一下出现。宿主已经 Show 且
                    // 尺寸/布局全部落定之后，再用快照层的 Region 把标题栏那条从上沿往下
                    // 摊开（140ms），客户区仍由快照盖着，RDP 全程不需要重排。
                    BeginTitleBarReveal(snapshot);
                    SaveView();
                    W_("big animation done " + form.Bounds);
                    // f27 fix 1a kept all 4 corners rounded through the zoom (10 -> 10).
                    // f28 fix 3: finish at BigCornerRadius so the snapshot's round
                    // matches the DWM-round real window instead of being slightly
                    // tighter (10 vs ~14), which made the four corners misalign.
                    // Start stays 10 to match the mini window it grows out of.
                }, 10, BigCornerRadius);
                return;
            }

            form.SetBounds(from.X, from.Y, from.Width, from.Height);
            // f28 fix 2: raise without activating (see RaiseBig).
            RaiseBig(false);
            ApplyWindowIcon();
            W_("big animation " + from + " -> " + target + " (fallback)");
            AnimateBounds(target, 380, () =>
            {
                form.MinimumSize = new Size(480, 300);
                BigRect = target;
                FocusRdp();
                ApplyWindowIcon();
                SaveView();
                W_("big animation done " + form.Bounds);
            }, null);
            return;
        }
        if (snapshot != null) snapshot.Dismiss();

        form.SetBounds(target.X, target.Y, target.Width, target.Height);
        form.MinimumSize = new Size(480, 300);
        if (Visible && !suspended)
        {
            // f28 fix 2: raise without activating; FocusRdp() self-guards on
            // foreground so it cannot steal focus here either.
            RaiseBig(false);
            FocusRdp();
        }
        // f57/问题3：suspended(=big+设置开着)时**不改变 z 序**（不压到 DSH 之后、不抬到前面、
        // 不 SW_HIDE），只做「可见 + 不透明」兜底；Visible==false 的圆点隐藏语义仍保留
        // SW_HIDE（故这里必须 && Visible，否则会把已隐藏的窗重新显示）。
        else if (suspended && Visible) { EnsureBigVisibleInSettings(); HideOverlay(); }
        else ShowWindow(form.Handle, SW_HIDE);
        SaveView();
        W_("big " + form.Bounds);
        }
        finally { switching = false; }
    }

    /// <summary>Win11 的 DWM 圆角；老系统退回 Region 圆角。</summary>
    static void ApplyCorners()
    {
        try
        {
            int pref = 2; // DWMWCP_ROUND
            int hr = DwmSetWindowAttribute(form.Handle, 33, ref pref, 4);
            W_("dwm corner hr=" + hr);
            cornerFallback = hr != 0;
            if (cornerFallback)
            {
                using (var path = new GraphicsPath())
                {
                    int d = 24, w = form.Width, h = form.Height;
                    path.AddArc(0, 0, d, d, 180, 90);
                    path.AddArc(w - d, 0, d, d, 270, 90);
                    path.AddArc(w - d, h - d, d, d, 0, 90);
                    path.AddArc(0, h - d, d, d, 90, 90);
                    path.CloseFigure();
                    form.Region = new Region(path);
                }
            }
        }
        catch (Exception e) { W_("corner failed " + e.Message); }
    }

    public static void BackToMini()
    {
        if (Mode != "big" || animating) return;
        W_("big title dblclick -> mini");
        EnterMini(true, true);
    }

    // 小屏上那两个按钮：✕ 只藏起来（写 flag，跟圆点同一套）；⤢ 直接变回大窗
    public static void CloseMini()
    {
        try
        {
            CancelAnimation();
            Visible = false;
            // f24: while a settings dialog keeps the mini parked, never truly hide
            // the RDP host (it stalls at state=2 and drops after ~15s). Keep it
            // shown off-screen; the hide intent lives in Visible=false +
            // hidden.flag, and RestoreFromSettings() honors it when the dialog
            // closes. The overlay is already hidden while parked.
            if (!settingsHidden) ShowWindow(form.Handle, SW_HIDE);
            HideOverlay();
            File.WriteAllText(HideFlag, "1", Encoding.UTF8);
            W_("mini closed by X");
            Status(true, 1, "connected");
        }
        catch (Exception e) { W_("close mini failed " + e.Message); }
    }

    public static void ExpandMini()
    {
        try
        {
            W_("mini expand -> big");
            EnterBig(true);
        }
        catch (Exception e) { W_("expand failed " + e.Message); }
    }

    // ==================================================================
    // f54：虚拟鼠标光标覆盖层（只画不交互；设计见 tools\f53-virtual-cursor-design.md）
    //   · CursorOverlay：form 的 owned 分层子窗口，只覆盖 form 客户区（不含标题栏）；
    //     WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW。
    //     绝不独立 topmost、绝不画到 form 客户区之外（交接文档 §8 第 1 条铁律）。
    //   · CursorAnim：动画状态机（队列 <=32、16ms Timer 只在动画期跑、空闲零开销）。
    //   · 只是视觉：不改 batches、不改发给 guestkey 的任何字节、不碰输入链路。
    // ==================================================================
    static CursorOverlay cursor;

    /// <summary>子会话桌面宽（与 ProcessAutomationCmd 的 rw 完全同源：W=0 回退主屏边界）。</summary>
    static int CursorDesktopW() { return W > 0 ? W : Screen.PrimaryScreen.Bounds.Width; }

    /// <summary>子会话桌面高（与 ProcessAutomationCmd 的 rh 完全同源）。</summary>
    static int CursorDesktopH() { return H > 0 ? H : Screen.PrimaryScreen.Bounds.Height; }

    /// <summary>惰性创建光标覆盖层（只建窗不 Show，等第一条视觉通知再 Show）。
    /// Handle 被系统连带销毁（form 切 FormBorderStyle 重建 HWND 时 owned 窗会一起没）也在这里自愈重建。</summary>
    static void EnsureCursorLayer()
    {
        try
        {
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
            if (cursor == null || cursor.IsDisposed || !cursor.IsHandleCreated)
            {
                try { if (cursor != null && !cursor.IsDisposed) cursor.Dispose(); } catch { }
                cursor = new CursorOverlay(form);
            }
            cursor.SetDesktop(CursorDesktopW(), CursorDesktopH());
            cursor.Follow();
        }
        catch (Exception e) { W_("cursor layer create failed " + e.Message); }
    }

    /// <summary>光标层此刻是否允许可见（与 HideOverlay 的隐藏源同口径）。</summary>
    static bool CursorLayerAllowed()
    {
        try
        {
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return false;
            if (!Visible) return false;                        // 用户隐藏（圆点隐藏 / 关闭）
            if (!form.Visible) return false;
            if (form.WindowState == FormWindowState.Minimized) return false;
            if (ownerGoneHidden) return false;                 // DSH 已退出：立刻藏
            if (settingsHidden) return false;                  // 设置停靠（mini）
            if (suspended) return false;                       // 设置停靠（big）/ 互斥期
            if (animating) return false;                       // 快照缩放动画期
            if (ownerAutoHidden) return false;                 // 被 owner 遮挡自动隐藏
            if (bigOwnerHidden) return false;                  // 大窗随 owner 隐藏
            // f54/S4：mini 首帧揭示期(Opacity=0.01，约 1.2s) / EnterBig DoEvents 窗口里，owned 层
            // 不吃 owner 的透明度，会以 100% 浮在几乎不可见的窗体上；Opacity<0.9 一律不显示。
            if (form.Opacity < 0.9) return false;
            return true;
        }
        catch { return false; }
    }

    /// <summary>跟 HideOverlay() 同一批隐藏：清空动画队列 + 停表 + 藏窗（避免动画残留）。</summary>
    static void HideCursorLayer()
    {
        try { CursorAnim.Clear(); }
        catch { }
    }

    /// <summary>几何跟随：客户区/位置变了才 SetBounds + 重算比例（没变时零开销）。</summary>
    static void FollowCursorLayer()
    {
        try
        {
            if (cursor == null || cursor.IsDisposed) return;
            cursor.SetDesktop(CursorDesktopW(), CursorDesktopH());
            cursor.Follow();
            RaiseCursorAboveOverlay();
        }
        catch { }
    }

    /// <summary>光标层压在按钮层之上（两者同为 form 的 owned 窗，只在兄弟间调 z 序，不碰 topmost）。</summary>
    static void RaiseCursorAboveOverlay()
    {
        try
        {
            if (cursor == null || cursor.IsDisposed || !cursor.IsHandleCreated || !cursor.Visible) return;
            if (overlay == null || overlay.IsDisposed || !overlay.IsHandleCreated || !overlay.Visible) return;
            SetWindowPos(cursor.Handle, overlay.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch { }
    }

    /// <summary>模式切换（EnterMini / EnterBig）：清空动画 + 丢弃旧坐标 + 重算比例（旧坐标不许残留）。</summary>
    static void ResetCursorLayer()
    {
        try
        {
            CursorAnim.Reset();
            if (cursor != null && !cursor.IsDisposed)
            {
                cursor.SetDesktop(CursorDesktopW(), CursorDesktopH());
                cursor.Follow();
            }
        }
        catch { }
    }

    /// <summary>退出清理：停表 + 释放覆盖层（FormClosing 正式退出路径 / DSH 退出看门狗）。</summary>
    static void DisposeCursorLayer()
    {
        try { CursorAnim.Clear(); } catch { }
        try { CursorAnim.ReleaseCursorIcons(); } catch { }   // f56：DestroyCursor 释放 .cur 句柄
        try
        {
            if (cursor != null)
            {
                if (!cursor.IsDisposed) cursor.Dispose();
                cursor = null;
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------
    // f54：光标动画状态机（只做视觉，不参与注入）
    //   · 队列上限 32（超出丢最旧）——AI 连发大量命令也打不满 UI 线程
    //   · System.Windows.Forms.Timer 16ms 只在有动画时 Start，播完（含淡出）即 Stop
    //   · move  ~140ms easeOutCubic 插值；click 双圈涟漪 ~420ms；scroll ↑/↓ ~360ms
    // ------------------------------------------------------------------
    static class CursorAnim
    {
        // f56：虚拟光标换成用户提供的实心三角箭头 .cur（32/48/64 三尺寸、热点 (1,1)）。
        // 只改这一行即可换色；5 个文件都随包发布（tools\assets\cursors\）。
        const string CursorAsset = "blue.cur";
        const int CursorHotspot = 1;                  // .cur 头里三帧热点均为 (1,1)，按 32px 档计
        // f57：用户反馈「虚拟光标太大」。f56 按 uiScale（已被夹在 0.6~1.5）选帧，永远选
        // 32px 档并以 32px 绘制；但大窗 640×360 显示 1920×1080 桌面时实际缩放只有
        // ≈0.333，32px 箭头盖住的桌面内容相当于 96px，视觉上大 3 倍。
        // 现在显示尺寸跟着「窗口/桌面真实缩放」走：target = clamp(round(32*realScale), 10, 48)。
        // 即「光标在虚拟屏幕里盖住的桌面像素数」在三种形态下基本一致（1:1 时恰好 32 个），
        // 而不是永远画 32 个屏幕像素——后者在缩小后的画面里会显得大 3~6 倍，影响观感。
        //   · 大窗 640×360 / 1920×1080 → realScale 0.333 → 11px
        //   · mini 320×180          → realScale 0.167 → 5.3 → 夹到 10px（保底可见）
        //   · 1:1 全屏              → realScale 1.0    → 32px（与系统箭头一致）
        // f59/追加需求1：mini 保底 8 → 10 —— 8px 在 320×180 的小窗里偏小、不易看清，
        // 10px 保证看得见又不过大；大窗(11)/1:1(32) 是纯比例值，不受下限影响，三态
        // 仍是三个不同尺寸（10 / 11 / 32），不是「一直都是一个大小」。
        // 源帧仍按 32/48/64 取「≥ target 的最小档」，由 DrawIconEx 降采样到 target：
        // 缩小用大帧，边缘不发虚；放大不超 48px（不出现「巨型箭头」）。
        // 64 档当前不会被选中（target 上限 48、48 档恰好 1:1 最清晰）——保留作素材，无害。
        const float CursorBaseSize = 32f;             // 与 .cur 32px 档一致的基准
        const int CursorMinPx = 12;                   // f79：mini 下限 10→12，配合光晕更醒目
        const int CursorMaxPx = 48;                   // 上限：等于 48px 档，绝不放到 64
        static readonly int[] CursorSizes = { 32, 48, 64 };
        static readonly IntPtr[] cursorIcons = new IntPtr[3];
        static readonly bool[] cursorTried = new bool[3];
        static bool cursorExitHooked;

        const int MaxItems = 32;
        const int MoveMs = 220;          // f79：140→220ms，移动更容易看清（带拖影）
        const int RippleMs = 560;        // f79：420→560ms，双圈 + 火花 + 闪光
        const int ScrollMs = 420;
        const int DownMs = 160;      // click 按下相位：箭头轻下沉 / 回弹
        const int DragFadeMs = 480;      // 拖动结束后轨迹/终点环的余像时长
        const int TrailMs = 340;         // 光标拖影寿命
        const int TrailMax = 12;
        const int HoldMs = 800;      // 最后一个事件结束后的保持时长
        const int FadeMs = 260;      // 之后的淡出时长（淡完 Hide + 停表）
        const int TickMs = 16;       // ≈60fps

        public class Ripple { public float X, Y; public int T0; public int Button; }
        public class ScrollFx { public float X, Y; public int T0; public int Dir; }

        static readonly System.Collections.Generic.List<Ripple> ripples = new System.Collections.Generic.List<Ripple>();
        static readonly System.Collections.Generic.List<ScrollFx> scrolls = new System.Collections.Generic.List<ScrollFx>();
        static System.Windows.Forms.Timer clock;
        static bool clockOn;

        // 光标位置一律存「子会话桌面像素」（= vd_* 的原始 x/y 域），绘制时才换算到层坐标：
        // 窗口缩放/比例变化时位置自动重映射，绝不残留旧比例的坐标。
        static bool hasPos;
        static float cx, cy;
        static bool moving;
        static float moveFromX, moveFromY, moveToX, moveToY;
        static int moveT0;
        static int lastEventTick;
        static int lastErrTick;

        // f79：拖动状态（真实输入由 guestkey 的 DRAG 渐进注入；宿主只负责视觉轨迹）
        static bool dragging;
        static float dragFromX, dragFromY, dragToX, dragToY;
        static int dragT0, dragDur, dragButton, dragEndAt;

        // f79：光标拖影（环状移位数组，最多 12 个采样点，零动态分配）
        static readonly float[] trailX = new float[TrailMax];
        static readonly float[] trailY = new float[TrailMax];
        static readonly int[] trailT = new int[TrailMax];
        static int trailN;
        static int lastTrailTick;

        // ---- 复用 GDI+ 资源（每帧零位图/零 GDI 句柄/零 DC 分配；Draw 每帧仅一个小小的委托闭包）----
        static readonly SolidBrush arrowFill = new SolidBrush(Color.White);
        static readonly SolidBrush arrowShadow = new SolidBrush(Color.Black);
        static readonly Pen arrowEdge = new Pen(Color.Black, 1.2f);
        static readonly Pen ringPen = new Pen(Color.White, 2f);
        static readonly Pen glowPen = new Pen(Color.White, 7f);
        static readonly Pen sparkPen = new Pen(Color.White, 1.8f);
        static readonly Pen trailPen = new Pen(Color.White, 3f);
        static readonly Pen dragGlowPen = new Pen(Color.White, 9f);
        static readonly Pen dragCorePen = new Pen(Color.White, 2.8f);
        static readonly Pen dragThinPen = new Pen(Color.White, 1.2f);
        static readonly Pen dragChevPen = new Pen(Color.White, 2f);
        static readonly SolidBrush fxFill = new SolidBrush(Color.White);
        static readonly SolidBrush dragDotBrush = new SolidBrush(Color.White);
        static readonly Pen scrollPen = new Pen(Color.White, 2f);
        static readonly PointF[] arrowPts = new PointF[7];
        static readonly PointF[] arrowShadowPts = new PointF[7];
        static readonly PointF[] chevPts = new PointF[3];
        static readonly PointF[] sparkPts = new PointF[2];
        // 经典箭头 7 点（尖端 (0,0)），基准高 19.5
        static readonly float[] ArrowX = { 0f, 0f, 4.2f, 7.0f, 9.6f, 6.9f, 11.8f };
        static readonly float[] ArrowY = { 0f, 16.5f, 12.8f, 19.5f, 18.4f, 11.8f, 11.8f };

        // ============ 对外入口（ProcessAutomationCmd 三处视觉通知） ============

        /// <summary>视觉通知：移动光标到子会话像素 (x, y)。只改动画状态，绝不同步阻塞。</summary>
        public static void Move(int x, int y)
        {
            try
            {
                int now = Environment.TickCount;
                EnsureCursorLayer();
                if (cursor == null || cursor.IsDisposed) return;
                AdvanceMove(now);
                if (!hasPos)
                {
                    // 首次：直接落位（没有「上一位置」可插值）
                    cx = x; cy = y; hasPos = true; moving = false;
                }
                else
                {
                    // 从「当前插值位置」起步：连发 move 是平滑滑过去，不是跳
                    moveFromX = cx; moveFromY = cy; moveToX = x; moveToY = y;
                    moveT0 = now;
                    moving = (moveFromX != moveToX || moveFromY != moveToY);
                    if (moving) AddTrail(cx, cy, now);
                    else { cx = moveToX; cy = moveToY; }
                }
                lastEventTick = now;
                Trim();
                if (!EnsureVisible()) return;
                StartClock();
                Draw(now);
            }
            catch (Exception e) { LogErr(e); }
        }

        /// <summary>视觉通知：在子会话像素 (x, y) 画点击特效（双圈 + 闪光 + 火花）。</summary>
        public static void Click(int x, int y, int button, int count)
        {
            try
            {
                int now = Environment.TickCount;
                EnsureCursorLayer();
                if (cursor == null || cursor.IsDisposed) return;
                AdvanceMove(now);
                if (!hasPos) { cx = x; cy = y; hasPos = true; moving = false; }
                else if (Math.Abs(cx - x) > 0.5f || Math.Abs(cy - y) > 0.5f)
                {
                    AddTrail(cx, cy, now);
                    moveFromX = cx; moveFromY = cy; moveToX = x; moveToY = y;
                    moveT0 = now; moving = true;
                }
                int n = count < 1 ? 1 : (count > 3 ? 3 : count);
                for (int i = 0; i < n; i++)
                {
                    Trim();
                    Ripple r = new Ripple();
                    r.X = x; r.Y = y;
                    r.T0 = now + i * 160;      // 与真实多击的 ~200ms 轮询间隔同量级
                    r.Button = button;
                    ripples.Add(r);
                }
                lastEventTick = now + (n - 1) * 160 + 120;
                if (!EnsureVisible()) return;
                StartClock();
                Draw(now);
            }
            catch (Exception e) { LogErr(e); }
        }

        /// <summary>视觉通知：从 (x1,y1) 拖到 (x2,y2)（真实输入由 guestkey DRAG 渐进注入）。</summary>
        public static void Drag(int x1, int y1, int x2, int y2, int button, int duration)
        {
            try
            {
                int now = Environment.TickCount;
                EnsureCursorLayer();
                if (cursor == null || cursor.IsDisposed) return;
                AdvanceMove(now);
                if (duration < 240) duration = 240;
                if (duration > 1200) duration = 1200;
                // 拖拽起点直接落位（与 guestkey 的 MD 操作一致），并重置拖影避免跨屏拉出假线
                cx = x1; cy = y1; hasPos = true; moving = false;
                dragFromX = x1; dragFromY = y1;
                dragToX = x2; dragToY = y2;
                dragT0 = now; dragDur = duration;
                dragButton = button;
                dragEndAt = 0;
                dragging = true;
                trailN = 0;
                AddTrail(x1, y1, now);
                lastEventTick = now;
                Trim();
                if (!EnsureVisible()) return;
                StartClock();
                Draw(now);
            }
            catch (Exception e) { LogErr(e); }
        }

        /// <summary>视觉通知：在子会话像素 (x, y) 画滚动箭头（delta>0 向上）。</summary>
        public static void Scroll(int x, int y, int delta)
        {
            try
            {
                int now = Environment.TickCount;
                EnsureCursorLayer();
                if (cursor == null || cursor.IsDisposed) return;
                AdvanceMove(now);
                if (!hasPos) { cx = x; cy = y; hasPos = true; moving = false; }
                else if (Math.Abs(cx - x) > 0.5f || Math.Abs(cy - y) > 0.5f)
                {
                    AddTrail(cx, cy, now);
                    moveFromX = cx; moveFromY = cy; moveToX = x; moveToY = y;
                    moveT0 = now; moving = true;
                }
                Trim();
                ScrollFx s = new ScrollFx();
                s.X = x; s.Y = y; s.T0 = now;
                s.Dir = delta >= 0 ? 1 : -1;   // delta>0 = 向上滚
                scrolls.Add(s);
                lastEventTick = now;
                if (!EnsureVisible()) return;
                StartClock();
                Draw(now);
            }
            catch (Exception e) { LogErr(e); }
        }

        /// <summary>清空动画 + 停表 + 藏窗（HideOverlay 同一批调用；位置记忆保留）。</summary>
        public static void Clear()
        {
            try
            {
                ripples.Clear();
                scrolls.Clear();
                moving = false;
                dragging = false;
                dragT0 = 0; dragEndAt = 0;
                trailN = 0;
                lastEventTick = 0;
                StopClock();
                if (cursor != null && !cursor.IsDisposed && cursor.Visible) cursor.Hide();
            }
            catch { }
        }

        /// <summary>模式切换：清空 + 丢掉位置记忆（旧坐标不许残留）。</summary>
        public static void Reset()
        {
            Clear();
            hasPos = false;
            cx = 0f; cy = 0f;
            moveFromX = 0f; moveFromY = 0f; moveToX = 0f; moveToY = 0f;
            moveT0 = 0;
            dragFromX = 0f; dragFromY = 0f; dragToX = 0f; dragToY = 0f;
            dragDur = 0; dragButton = 0;
            trailN = 0;
        }

        // ============ 内部：队列 / 定时器 / 绘制 ============

        static void Trim()
        {
            // 队列上限 32：超出丢最旧（先丢老涟漪，再丢老滚动）
            while (ripples.Count + scrolls.Count + (moving ? 1 : 0) + (dragging ? 1 : 0) >= MaxItems)
            {
                if (ripples.Count > 0) { ripples.RemoveAt(0); continue; }
                if (scrolls.Count > 0) { scrolls.RemoveAt(0); continue; }
                break;
            }
        }

        /// <summary>f79：记录一个光标拖影采样点（桌面像素）；同一位置 28ms 内不重复记。</summary>
        static void AddTrail(float x, float y, int now)
        {
            if (trailN > 0)
            {
                int last = trailN - 1;
                float dx = x - trailX[last], dy = y - trailY[last];
                if (dx * dx + dy * dy < 0.49f && now - trailT[last] < 28) return;
            }
            if (trailN >= TrailMax)
            {
                for (int i = 1; i < TrailMax; i++)
                {
                    trailX[i - 1] = trailX[i]; trailY[i - 1] = trailY[i]; trailT[i - 1] = trailT[i];
                }
                trailN = TrailMax - 1;
            }
            trailX[trailN] = x; trailY[trailN] = y; trailT[trailN] = now;
            trailN++;
            lastTrailTick = now;
        }

        static bool DragFxAlive(int now)
        {
            if (dragT0 == 0) return false;
            int end = dragEndAt != 0 ? dragEndAt : dragT0 + dragDur;
            return now <= end + DragFadeMs;
        }

        static Color Accent(int button, int alpha)
        {
            if (button == 1) return Color.FromArgb(alpha, 255, 159, 64);    // 右键：琥珀橙
            if (button == 2) return Color.FromArgb(alpha, 176, 114, 255);   // 中键：紫
            return Color.FromArgb(alpha, 66, 168, 255);                     // 左键/默认：青蓝
        }

        static bool EnsureVisible()
        {
            try
            {
                if (cursor == null || cursor.IsDisposed) return false;
                if (!CursorLayerAllowed()) return false;
                cursor.SetDesktop(CursorDesktopW(), CursorDesktopH());
                // ShowWithoutActivation + WS_EX_NOACTIVATE：Show 不抢焦点
                if (!cursor.Visible) cursor.Show();
                // owner 被 SW_HIDE / 最小化时系统会连带藏掉 owned 窗，而 WinForms 的 Visible
                // 仍是 true —— 这里按真实可见性补一次 SW_SHOWNOACTIVATE，避免「有动画却看不见」
                if (cursor.IsHandleCreated && !IsWindowVisible(cursor.Handle))
                    ShowWindow(cursor.Handle, SW_SHOWNOACTIVATE);
                cursor.Follow();                    // Show 之后 Handle 才存在；先摆好 Bounds
                RaiseCursorAboveOverlay();
                return true;
            }
            catch (Exception e) { LogErr(e); return false; }
        }

        static void StartClock()
        {
            if (clock == null)
            {
                clock = new System.Windows.Forms.Timer();
                clock.Interval = TickMs;
                clock.Tick += Tick;
            }
            if (!clockOn) { clock.Start(); clockOn = true; }
        }

        static void StopClock()
        {
            try { if (clock != null) clock.Stop(); } catch { }
            clockOn = false;
        }

        static void Tick(object sender, EventArgs e)
        {
            try
            {
                if (cursor == null || cursor.IsDisposed) { StopClock(); return; }
                if (!CursorLayerAllowed()) { Clear(); return; }
                int now = Environment.TickCount;
                AdvanceMove(now);
                for (int i = ripples.Count - 1; i >= 0; i--)
                    if (now - ripples[i].T0 >= RippleMs) ripples.RemoveAt(i);
                for (int i = scrolls.Count - 1; i >= 0; i--)
                    if (now - scrolls[i].T0 >= ScrollMs) scrolls.RemoveAt(i);
                if (dragEndAt != 0 && now - dragEndAt >= DragFadeMs) { dragT0 = 0; dragEndAt = 0; }
                // 队列空且淡出结束 → 停表 + 藏窗（空闲零定时器、零重绘）
                if (!moving && !dragging && !DragFxAlive(now) && ripples.Count == 0 && scrolls.Count == 0
                    && now - lastEventTick >= HoldMs + FadeMs)
                {
                    StopClock();
                    if (cursor.Visible) cursor.Hide();
                    return;
                }
                Draw(now);
            }
            catch (Exception ex)
            {
                LogErr(ex);
                StopClock();
                try { if (cursor != null && !cursor.IsDisposed && cursor.Visible) cursor.Hide(); } catch { }
            }
        }

        static void AdvanceMove(int now)
        {
            if (dragging)
            {
                float p = (now - dragT0) / (float)dragDur;
                if (p >= 1f)
                {
                    cx = dragToX; cy = dragToY; dragging = false; dragEndAt = now;
                    lastEventTick = now;
                    AddTrail(cx, cy, now);
                    return;
                }
                if (p < 0f) p = 0f;
                cx = dragFromX + (dragToX - dragFromX) * p;
                cy = dragFromY + (dragToY - dragFromY) * p;
                AddTrail(cx, cy, now);
                return;
            }
            if (!moving) return;
            float mp = (now - moveT0) / (float)MoveMs;
            if (mp >= 1f)
            {
                cx = moveToX; cy = moveToY; moving = false;
                AddTrail(cx, cy, now);
                return;
            }
            if (mp <= 0f) return;
            float e = EaseOutCubic(mp);
            cx = moveFromX + (moveToX - moveFromX) * e;
            cy = moveFromY + (moveToY - moveFromY) * e;
            AddTrail(cx, cy, now);
        }

        static float EaseOutCubic(float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            float u = 1f - t;
            return 1f - u * u * u;
        }

        static void Draw(int now)
        {
            if (cursor == null || cursor.IsDisposed || !cursor.IsHandleCreated) return;
            if (!cursor.Visible) return;
            if (!CursorLayerAllowed()) return;
            AdvanceMove(now);
            int idle = now - lastEventTick;
            float arrowAlpha = 1f;
            if (idle > HoldMs)
            {
                float f = 1f - (idle - HoldMs) / (float)FadeMs;
                arrowAlpha = f < 0f ? 0f : (f > 1f ? 1f : f);
            }
            float sink = 0f;
            float press = 1f;
            for (int i = 0; i < ripples.Count; i++)
            {
                int el = now - ripples[i].T0;
                if (el < 0 || el >= DownMs) continue;
                float d = 1f - el / (float)DownMs;
                if (d > sink) sink = d;
                float ps = 0.84f + 0.16f * EaseOutCubic(el / (float)DownMs);
                if (ps < press) press = ps;
            }
            if (dragging || (dragEndAt != 0 && now - dragEndAt < 140)) press = Math.Min(press, 0.86f);
            PointF lp = cursor.ToLayer(cx, cy);
            float lx = lp.X;
            float ly = lp.Y + sink * 1.2f;          // 点击按下相位：箭头轻下沉
            float ui = cursor.UiScale;              // 涟漪/特效仍用夹紧倍率（mini 上也看得见）
            float real = cursor.RealScale;          // f57：光标本体跟真实缩放走（不夹 0.6）
            cursor.PaintFrame(delegate(Graphics g)
            {
                DrawDragRibbon(g, now, ui);
                DrawTrail(g, now, ui);
                for (int i = 0; i < ripples.Count; i++) DrawRipple(g, ripples[i], now, ui);
                for (int i = 0; i < scrolls.Count; i++) DrawScroll(g, scrolls[i], now, ui);
                if (arrowAlpha > 0.004f)
                {
                    DrawCursorHalo(g, lx, ly, real, ui, arrowAlpha, now);
                    DrawCursor(g, lx, ly, ui, real, arrowAlpha, press);
                }
            });
        }

        /// <summary>f59/追加需求1：目标显示像素 = clamp(round(32 * realScale), 10, 48)。
        /// realScale 是 CursorOverlay 里 UpdateScale 的 sc = min(客户区/桌面) —— 未经
        /// 0.6~1.5 夹紧的真实缩放。窗口越大/桌面越大，箭头按比例变小；1:1 时正好 32px。
        /// 语义 = 光标盖住的「虚拟桌面像素」数基本恒定（跟着虚拟屏幕走），不是固定屏幕像素。
        /// 三态：mini 320×180→10px（下限）、大窗 640×360→11px、1:1→32px。
        /// realScale 异常（≤0 / NaN）时按 1:1 处理，绝不返回 0 让光标消失。</summary>
        static int CursorTargetPx(float realScale)
        {
            float s = realScale;
            if (!(s > 0f) || float.IsNaN(s) || float.IsInfinity(s)) s = 1f;
            int px = (int)Math.Round(CursorBaseSize * s);
            if (px < CursorMinPx) px = CursorMinPx;
            if (px > CursorMaxPx) px = CursorMaxPx;
            return px;
        }

        /// <summary>f57：源帧仍按 32/48/64 三档，取「≥ targetPx 的最小档」—— 缩小时用大帧
        /// 降采样（边缘不发虚），1:1（32px）走 32px 档，与 f56 的 100% 行为一致。
        /// 加载（LoadImage 选帧）与绘制（DrawIconEx 目标框）共用此函数，杜绝两处漂移。</summary>
        static int CursorFrameIndex(int targetPx)
        {
            if (targetPx <= CursorSizes[0]) return 0;
            if (targetPx <= CursorSizes[1]) return 1;
            return 2;
        }

        /// <summary>读取并缓存用户 .cur 素材（LoadImage 直接从多尺寸 .cur 挑最合适的帧，
        /// 保留 32bpp alpha 与 (1,1) 热点）。失败时回退到内置 GDI+ 箭头，不让光标消失。</summary>
        static IntPtr GetCursorIcon(int idx)
        {
            if (cursorTried[idx]) return cursorIcons[idx];
            cursorTried[idx] = true;
            try
            {
                if (!cursorExitHooked)
                {
                    AppDomain.CurrentDomain.ProcessExit += (s, e) => ReleaseCursorIcons();
                    cursorExitHooked = true;
                }
                string path = System.IO.Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "assets", "cursors", CursorAsset);
                if (!System.IO.File.Exists(path))
                {
                    W_("cursor asset missing: " + path);
                    return IntPtr.Zero;
                }
                // IMAGE_CURSOR=2 / LR_LOADFROMFILE=0x0008；cx/cy 指定要挑的帧尺寸。
                IntPtr h = LoadImage(IntPtr.Zero, path, 2, CursorSizes[idx], CursorSizes[idx], 0x0008);
                if (h == IntPtr.Zero) h = LoadCursorFromFile(path);
                cursorIcons[idx] = h;
                W_("cursor asset " + CursorAsset + " size=" + CursorSizes[idx] + " loaded=" + (h != IntPtr.Zero));
                return h;
            }
            catch (Exception e) { LogErr(e); return IntPtr.Zero; }
        }

        /// <summary>统一退出清理：释放 LoadImage/LoadCursorFromFile 拿到的 HCURSOR。</summary>
        public static void ReleaseCursorIcons()
        {
            for (int i = 0; i < cursorIcons.Length; i++)
            {
                try { if (cursorIcons[i] != IntPtr.Zero) DestroyCursor(cursorIcons[i]); } catch { }
                cursorIcons[i] = IntPtr.Zero;
                cursorTried[i] = false;
            }
        }

        static void DrawCursorHalo(Graphics g, float x, float y, float realScale, float ui, float alpha, int now)
        {
            if (alpha <= 0.004f) return;
            float fx = Math.Max(ui, 0.85f);
            int target = CursorTargetPx(realScale);
            float rad = Math.Max(11.5f * fx, target * 0.68f);
            int button = dragging ? dragButton : 0;
            int pulse = dragging ? (int)(26 * (0.5 + 0.5 * Math.Sin(now * 0.013))) : 0;
            int baseA = (int)Math.Round(alpha * (dragging ? 150 : 112));
            fxFill.Color = Accent(button, Math.Min(255, baseA / 3));
            g.FillEllipse(fxFill, x - rad, y - rad, rad * 2f, rad * 2f);
            glowPen.Color = Accent(button, Math.Min(255, baseA / 2 + pulse / 3));
            glowPen.Width = Math.Max(2.6f, 5.0f * fx);
            g.DrawEllipse(glowPen, x - rad, y - rad, rad * 2f, rad * 2f);
            ringPen.Color = Accent(button, Math.Min(255, baseA + 24 + pulse));
            ringPen.Width = Math.Max(1.5f, 1.9f * fx);
            g.DrawEllipse(ringPen, x - rad, y - rad, rad * 2f, rad * 2f);
        }

        static void DrawCursor(Graphics g, float x, float y, float ui, float realScale, float alpha, float press)
        {
            // f57：显示尺寸跟真实缩放走；源帧取「≥ target 的最小档」，再把该帧缩到 target。
            int target = CursorTargetPx(realScale);
            if (press < 0.999f)
            {
                target = (int)Math.Round(target * press);
                if (target < 8) target = 8;
            }
            IntPtr h = GetCursorIcon(CursorFrameIndex(target));
            if (h == IntPtr.Zero)
            {
                DrawArrow(g, x, y, ui, alpha);      // 资源缺失/加载失败：保留旧箭头兜底
                return;
            }
            // 热点：素材头是 32px 档的 (1,1)。缩到 target 后按同一比例映射，箭头尖端
            // 仍然落在逻辑目标点（32px 时恰好仍是 1px，与 f56 完全一致；11px 时 0.34px）。
            float hot = CursorHotspot * (target / CursorBaseSize);
            int px = (int)Math.Round(x - hot);
            int py = (int)Math.Round(y - hot);
            cursor.DrawCursorIcon(h, target, px, py, alpha);
        }

        static void DrawArrow(Graphics g, float x, float y, float ui, float alpha)
        {
            int a = (int)Math.Round(255.0 * alpha);
            if (a <= 2) return;
            float size = Math.Max(10f, 20f * ui);   // mini 下也不小于 10px
            float k = size / 19.5f;
            for (int i = 0; i < 7; i++)
            {
                arrowPts[i] = new PointF(x + ArrowX[i] * k, y + ArrowY[i] * k);
                arrowShadowPts[i] = new PointF(x + ArrowX[i] * k + 1f, y + ArrowY[i] * k + 1f);
            }
            arrowShadow.Color = Color.FromArgb(a * 60 / 255, 0, 0, 0);
            g.FillPolygon(arrowShadow, arrowShadowPts);
            arrowFill.Color = Color.FromArgb(a, 255, 255, 255);
            g.FillPolygon(arrowFill, arrowPts);
            arrowEdge.Color = Color.FromArgb(a, 26, 26, 30);
            arrowEdge.Width = Math.Max(1f, 1.25f * k);
            arrowEdge.LineJoin = LineJoin.Round;
            g.DrawPolygon(arrowEdge, arrowPts);
        }

        // f79：拖动轨迹 ==== 发光宽线 + 主色线 + 内部高光 + 流动箭头 + 起点/抓取点/终点爆发
        static void DrawDragRibbon(Graphics g, int now, float ui)
        {
            if (dragT0 == 0 || dragDur <= 0) return;
            int endTick = dragEndAt != 0 ? dragEndAt : dragT0 + dragDur;
            if (now < dragT0) return;
            float fade = 1f;
            if (!dragging && dragEndAt != 0 && now > dragEndAt)
            {
                float q = (now - dragEndAt) / (float)DragFadeMs;
                if (q >= 1f) return;
                fade = 1f - q;
            }
            float fx = Math.Max(ui, 0.85f);
            PointF s = cursor.ToLayer(dragFromX, dragFromY);
            PointF e = cursor.ToLayer(dragToX, dragToY);
            PointF c = cursor.ToLayer(cx, cy);
            float dfx = e.X - s.X, dfy = e.Y - s.Y;
            float dist = (float)Math.Sqrt(dfx * dfx + dfy * dfy);
            PointF head = (dragging && now <= endTick) ? c : e;

            // 底层柔光
            dragGlowPen.StartCap = LineCap.Round; dragGlowPen.EndCap = LineCap.Round;
            dragGlowPen.Color = Accent(dragButton, (int)(72 * fade));
            dragGlowPen.Width = Math.Max(5f, 9f * fx);
            g.DrawLine(dragGlowPen, s, head);
            // 主轨迹
            dragCorePen.StartCap = LineCap.Round; dragCorePen.EndCap = LineCap.Round;
            dragCorePen.Color = Accent(dragButton, (int)(226 * fade));
            dragCorePen.Width = Math.Max(2.2f, 2.9f * fx);
            g.DrawLine(dragCorePen, s, head);
            // 内层高光
            dragThinPen.Color = Color.FromArgb((int)(185 * fade), 255, 255, 255);
            dragThinPen.Width = Math.Max(0.9f, 1.1f * fx);
            g.DrawLine(dragThinPen, s, head);

            // 起点标记
            float r0 = Math.Max(2.4f, 4.4f * fx);
            dragDotBrush.Color = Accent(dragButton, (int)(235 * fade));
            g.FillEllipse(dragDotBrush, s.X - r0, s.Y - r0, r0 * 2f, r0 * 2f);
            dragThinPen.Color = Color.FromArgb((int)(170 * fade), 255, 255, 255);
            dragThinPen.Width = Math.Max(1f, 1.5f * fx);
            g.DrawEllipse(dragThinPen, s.X - r0, s.Y - r0, r0 * 2f, r0 * 2f);

            if (dragging)
            {
                // 沿轨迹流动的箭头
                if (dist > 26f)
                {
                    float ux = dfx / dist, uy = dfy / dist;
                    float px = -uy, py = ux;
                    float phase = (now % 700) / 700f;
                    dragChevPen.StartCap = LineCap.Round; dragChevPen.EndCap = LineCap.Round;
                    dragChevPen.Width = Math.Max(1.6f, 2.2f * fx);
                    for (int k = 0; k < 3; k++)
                    {
                        float t = (phase + k / 3f) % 1f;
                        float mx = s.X + (c.X - s.X) * t, my = s.Y + (c.Y - s.Y) * t;
                        float sz = Math.Max(3.6f, 5.4f * fx);
                        chevPts[0] = new PointF(mx - ux * sz * 0.7f + px * sz, my - uy * sz * 0.7f + py * sz);
                        chevPts[1] = new PointF(mx + ux * sz * 0.7f, my + uy * sz * 0.7f);
                        chevPts[2] = new PointF(mx - ux * sz * 0.7f - px * sz, my - uy * sz * 0.7f - py * sz);
                        float ca = 225f * fade * (0.45f + 0.55f * t);
                        dragChevPen.Color = Accent(dragButton, (int)ca);
                        g.DrawLines(dragChevPen, chevPts);
                    }
                }
                // 当前抓取点脉冲圈
                float pulse = 0.5f + 0.5f * (float)Math.Sin(now * 0.014);
                float rr = (8.5f + 3.5f * pulse) * fx;
                glowPen.Color = Accent(dragButton, (int)(70 + 40 * pulse));
                glowPen.Width = Math.Max(3f, 5.5f * fx);
                g.DrawEllipse(glowPen, c.X - rr, c.Y - rr, rr * 2f, rr * 2f);
                ringPen.Color = Accent(dragButton, (int)(170 + 70 * pulse));
                ringPen.Width = Math.Max(1.8f, 2.2f * fx);
                g.DrawEllipse(ringPen, c.X - rr, c.Y - rr, rr * 2f, rr * 2f);
            }
            else if (dragEndAt != 0 && now >= dragEndAt)
            {
                // 松手：终点双圈扩散
                float q = (now - dragEndAt) / (float)DragFadeMs;
                if (q < 0f) q = 0f;
                if (q < 1f)
                {
                    float ex = EaseOutCubic(q);
                    float rr = (8f + 24f * ex) * fx;
                    int a = (int)(230 * Math.Pow(1.0 - q, 1.25));
                    ringPen.Color = Accent(dragButton, a);
                    ringPen.Width = Math.Max(1.8f, 2.4f * fx);
                    g.DrawEllipse(ringPen, e.X - rr, e.Y - rr, rr * 2f, rr * 2f);
                    float rr2 = (4f + 14f * ex) * fx;
                    int a2 = (int)(170 * Math.Pow(1.0 - q, 1.4));
                    dragThinPen.Color = Color.FromArgb(a2, 255, 255, 255);
                    dragThinPen.Width = Math.Max(1.1f, 1.6f * fx);
                    g.DrawEllipse(dragThinPen, e.X - rr2, e.Y - rr2, rr2 * 2f, rr2 * 2f);
                    dragDotBrush.Color = Accent(dragButton, (int)(210 * (1f - q)));
                    float r1 = Math.Max(2.2f, 3.6f * fx);
                    g.FillEllipse(dragDotBrush, e.X - r1, e.Y - r1, r1 * 2f, r1 * 2f);
                }
            }
        }

        // f79：移动拖影（最近 12 个采样点，按时间衰减）
        static void DrawTrail(Graphics g, int now, float ui)
        {
            if (trailN < 1) return;
            float fx = Math.Max(ui, 0.85f);
            int button = (dragging || (dragEndAt != 0 && now - dragEndAt < DragFadeMs)) ? dragButton : 0;
            trailPen.StartCap = LineCap.Round;
            trailPen.EndCap = LineCap.Round;
            trailPen.LineJoin = LineJoin.Round;
            bool any = false;
            for (int i = 1; i < trailN; i++)
            {
                int age = now - trailT[i];
                if (age < 0) age = 0;
                if (age > TrailMs) continue;
                float rec = 1f - age / (float)TrailMs;
                float a = 190f * rec * rec;
                if (a <= 2f) continue;
                PointF p1 = cursor.ToLayer(trailX[i - 1], trailY[i - 1]);
                PointF p2 = cursor.ToLayer(trailX[i], trailY[i]);
                trailPen.Color = Accent(button, (int)a);
                trailPen.Width = Math.Max(1.2f, (1.2f + 3.2f * rec) * fx);
                g.DrawLine(trailPen, p1, p2);
                any = true;
            }
            if (!any) return;
            int last = trailN - 1;
            int ageL = now - trailT[last];
            if (ageL >= 0 && ageL <= TrailMs)
            {
                float rec = 1f - ageL / (float)TrailMs;
                PointF p = cursor.ToLayer(trailX[last], trailY[last]);
                float rr = Math.Max(1.6f, (2.2f + 2.8f * rec) * fx);
                dragDotBrush.Color = Accent(button, (int)(210f * rec));
                g.FillEllipse(dragDotBrush, p.X - rr, p.Y - rr, rr * 2f, rr * 2f);
            }
        }

        // f79：点击特效 ==== 青蓝/橙/紫主色 + 双圈 + 中心闪光 + 八向火花
        static void DrawRipple(Graphics g, Ripple r, int now, float ui)
        {
            int el = now - r.T0;
            if (el < 0 || el >= RippleMs) return;
            float p = el / (float)RippleMs;
            float e = EaseOutCubic(p);
            float fade = (float)Math.Pow(1.0 - p, 1.15);
            float fx = Math.Max(ui, 0.85f);
            PointF c = cursor.ToLayer(r.X, r.Y);

            // 中心柔光闪光（前 45%）
            if (p < 0.45f)
            {
                float q = p / 0.45f;
                float rad = (5f + 13f * q) * fx;
                fxFill.Color = Accent(r.Button, (int)(105 * (1f - q)));
                g.FillEllipse(fxFill, c.X - rad, c.Y - rad, rad * 2f, rad * 2f);
            }
            // 外发光主环
            float rad1 = (9f + 32f * e) * fx;
            glowPen.Color = Accent(r.Button, (int)(55 * fade));
            glowPen.Width = Math.Max(3f, 6.5f * fx);
            g.DrawEllipse(glowPen, c.X - rad1, c.Y - rad1, rad1 * 2f, rad1 * 2f);
            ringPen.Color = Accent(r.Button, (int)(238 * fade));
            ringPen.Width = Math.Max(1.8f, 2.4f * fx);
            g.DrawEllipse(ringPen, c.X - rad1, c.Y - rad1, rad1 * 2f, rad1 * 2f);
            // 延迟第二圈
            if (p > 0.14f)
            {
                float p2 = (p - 0.14f) / 0.86f;
                float e2 = EaseOutCubic(p2);
                float fade2 = (float)Math.Pow(1.0 - p2, 1.45);
                float rad2 = (5f + 23f * e2) * fx;
                dragThinPen.Color = Accent(r.Button, (int)(185 * fade2));
                dragThinPen.Width = Math.Max(1.2f, 1.7f * fx);
                g.DrawEllipse(dragThinPen, c.X - rad2, c.Y - rad2, rad2 * 2f, rad2 * 2f);
            }
            // 八向火花
            if (p < 0.82f)
            {
                float sa = (float)Math.Pow(1.0 - p / 0.82f, 1.45);
                sparkPen.StartCap = LineCap.Round; sparkPen.EndCap = LineCap.Round;
                sparkPen.Width = Math.Max(1.3f, 1.9f * fx);
                sparkPen.Color = Accent(r.Button, (int)(230 * sa));
                float rIn = (13f + 27f * e) * fx;
                float len = (5.5f + 7.5f * (1f - p)) * fx;
                for (int i = 0; i < 8; i++)
                {
                    double ang = i * Math.PI / 4.0 + Math.PI / 8.0;
                    float ux = (float)Math.Cos(ang), uy = (float)Math.Sin(ang);
                    sparkPts[0] = new PointF(c.X + ux * rIn, c.Y + uy * rIn);
                    sparkPts[1] = new PointF(c.X + ux * (rIn + len), c.Y + uy * (rIn + len));
                    g.DrawLines(sparkPen, sparkPts);
                }
            }
            // 中心白点
            if (p < 0.5f)
            {
                float q = p / 0.5f;
                float cr = Math.Max(1.2f, 3.6f * (1f - q) * fx);
                dragDotBrush.Color = Color.FromArgb((int)(230 * (1f - q)), 255, 255, 255);
                g.FillEllipse(dragDotBrush, c.X - cr, c.Y - cr, cr * 2f, cr * 2f);
            }
        }

        static void DrawScroll(Graphics g, ScrollFx s, int now, float ui)
        {
            int el = now - s.T0;
            if (el < 0 || el >= ScrollMs) return;
            float p = el / (float)ScrollMs;
            float e = EaseOutCubic(p);
            float fade = p < 0.15f ? p / 0.15f : (1f - p) / 0.55f;   // 前 15% 淡入、后 55% 淡出
            if (fade > 1f) fade = 1f;
            if (fade < 0f) fade = 0f;
            int a = (int)Math.Round(238.0 * fade);
            if (a <= 2) return;
            float fx = Math.Max(ui, 0.85f);
            PointF c = cursor.ToLayer(s.X, s.Y);
            float x0 = c.X + 19f * fx;                       // 光标右侧
            float y0 = c.Y - s.Dir * (12f * fx * e);         // 位移
            float half = 4.8f * fx;
            float dh = 5.2f * fx;
            float tail = dh * 2.0f;
            scrollPen.Color = Color.FromArgb(a * 70 / 255, 0, 0, 0);
            scrollPen.Width = Math.Max(3.2f, 4.4f * fx);
            scrollPen.StartCap = LineCap.Round;
            scrollPen.EndCap = LineCap.Round;
            scrollPen.LineJoin = LineJoin.Round;
            float ox = 1.2f * fx, oy = 1.2f * fx;
            if (s.Dir > 0)
            {
                chevPts[0] = new PointF(x0 - half + ox, y0 + dh + oy);
                chevPts[1] = new PointF(x0 + ox, y0 + oy);
                chevPts[2] = new PointF(x0 + half + ox, y0 + dh + oy);
                g.DrawLines(scrollPen, chevPts);
                g.DrawLine(scrollPen, x0 + ox, y0 + oy, x0 + ox, y0 + tail + oy);
            }
            else
            {
                chevPts[0] = new PointF(x0 - half + ox, y0 - dh + oy);
                chevPts[1] = new PointF(x0 + ox, y0 + oy);
                chevPts[2] = new PointF(x0 + half + ox, y0 - dh + oy);
                g.DrawLines(scrollPen, chevPts);
                g.DrawLine(scrollPen, x0 + ox, y0 + oy, x0 + ox, y0 - tail + oy);
            }
            scrollPen.Color = Accent(0, a);
            scrollPen.Width = Math.Max(1.8f, 2.4f * fx);
            if (s.Dir > 0)
            {
                chevPts[0] = new PointF(x0 - half, y0 + dh);
                chevPts[1] = new PointF(x0, y0);
                chevPts[2] = new PointF(x0 + half, y0 + dh);
                g.DrawLines(scrollPen, chevPts);
                g.DrawLine(scrollPen, x0, y0, x0, y0 + tail);
            }
            else
            {
                chevPts[0] = new PointF(x0 - half, y0 - dh);
                chevPts[1] = new PointF(x0, y0);
                chevPts[2] = new PointF(x0 + half, y0 - dh);
                g.DrawLines(scrollPen, chevPts);
                g.DrawLine(scrollPen, x0, y0, x0, y0 - tail);
            }
        }

        // f56：.cur 资源加载（只读文件，不注入、不改系统光标）
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadImage(IntPtr hinst, string lpszName, uint uType,
            int cxDesired, int cyDesired, uint fuLoad);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadCursorFromFile(string lpFileName);
        [DllImport("user32.dll")]
        static extern bool DestroyCursor(IntPtr hCursor);

        static void LogErr(Exception e)
        {
            try
            {
                int now = Environment.TickCount;
                if (now - lastErrTick < 5000) return;   // 节流：绝不刷爆日志
                lastErrTick = now;
                W_("cursor anim failed " + e.GetType().Name + " " + e.Message);
            }
            catch { }
        }
    }
}


class HostForm : Form
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct NCCALCSIZE_PARAMS { public RECT r0, r1, r2; public IntPtr lppos; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

    // 小屏/隐藏启动时窗口绝不能抢 DSH 的前台：一抢，DSH 掉到后台，
    // 小屏就会看起来压到别的软件上，设置也会被顶掉。
    // f32 验证：bootMini（Mode=="mini"）与 --hidden（PreparedHidden）两条启动路径
    // 这里都返回 true，form.Show() 首显本就是 SW_SHOWNOACTIVATE —— f31 之前怀疑的
    // "首显带激活"不成立。真正的 DSH 掉底根因是 owned window + HWND_BOTTOM 压底
    // （见 Run 启动段与 ShowMiniWindow 首显段的 f32 fix 注释），此属性保留作为
    // 前台防线之一。大窗直接启动（不带 --hidden）仍按原语义激活，交给 RaiseBig。
    protected override bool ShowWithoutActivation
    {
        get { return P.IsMiniMode || P.IsPreparedHidden; }
    }

    protected override void WndProc(ref Message m)
    {
        // 小屏：去掉非客户区，客户区铺满整个窗口；圆角交给 DWM，不用 WS_THICKFRAME，避免白色外框。
        if (m.Msg == 0x0083 && P.IsMiniMode)
        {
            if (m.WParam != IntPtr.Zero)
            {
                RECT r; GetWindowRect(m.HWnd, out r);
                var np = (NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(NCCALCSIZE_PARAMS));
                np.r0 = r;
                Marshal.StructureToPtr(np, m.LParam, false);
            }
            m.Result = IntPtr.Zero;
            return;
        }
        // f66：双击标题栏缩回小屏改在窗体自身 WndProc 里拦（WM_NCLBUTTONDBLCLK=0xA3）。
        // 旧 TitleDblHook(NativeWindow) 挂在 form.Handle 上，而 EnterBig 切
        // FormBorderStyle=Sizable 会重建 HWND —— 钩子一旦落在旧句柄上，双击就退化成系统原生
        // 「最大化」（= 视频 f287 突然整屏窗口）。窗体自己的 WndProc 跟着 HWND 走，永不失效。
        if (m.Msg == 0xA3 && P.IsBigMode)
        {
            try { P.BackToMini(); } catch { }
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }
}

class TitleDblHook : NativeWindow
{
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0xA3) { try { P.BackToMini(); } catch { } return; }
        base.WndProc(ref m);
    }
}

class SnapshotOverlay : Form
{
    Bitmap frame;
    Rectangle canvasRect;
    Rectangle drawAbs;
    int cornerRadius;
    Rectangle revealStripAbs;   // f69：标题栏卷帘已露出的区域（逐像素 alpha 下等价于旧版窗口 Region 挖洞）
    public bool ClickThrough;

    // ---- f69：逐像素 alpha 分层窗（UpdateLayeredWindow）资源，复用 CursorOverlay 的已验证通路 ----
    IntPtr memDc, dibHbm, dibBits;
    Bitmap frameBmp;            // 包在 DIB 内存上的 32bpp 预乘 alpha 画布（GDI+ 直接画进去，ULW 读同一块内存）
    Graphics frameG;
    int surfW, surfH;

    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE2 size, IntPtr srcDc, ref POINT src, int key, ref BLEND blend, int flags);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE2 { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;
    const int WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x00000020,
              WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;

    SnapshotOverlay(Bitmap bmp)
    {
        frame = bmp;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);
    }

    /// <summary>
    /// f65：本进程是 DPI-unaware（见 DpiFix）。WinForms/Graphics 的坐标是逻辑像素，
    /// 而 CopyFromScreen 底层 BitBlt 直接按物理像素抓屏：用来把物理分辨率截图缩回逻辑尺寸。
    /// （f69 起动画层不再抓整块屏幕底图，此函数只服务于 FromScreen 截图降级路径。）
    /// </summary>
    static void CopyScreenTo(Graphics g, Rectangle logicalSrc, Rectangle destLogical)
    {
        if (!DpiFix.IsScaled)
        {
            g.CopyFromScreen(logicalSrc.Location, destLogical.Location, logicalSrc.Size, CopyPixelOperation.SourceCopy);
            return;
        }
        Rectangle phys = DpiFix.ToPhysical(logicalSrc);
        try { phys.Intersect(DpiFix.ToPhysical(SystemInformation.VirtualScreen)); } catch { }
        if (phys.Width < 1 || phys.Height < 1) return;
        using (var shot = new Bitmap(phys.Width, phys.Height, PixelFormat.Format32bppRgb))
        {
            using (var sg = Graphics.FromImage(shot))
                sg.CopyFromScreen(phys.Location, Point.Empty, phys.Size, CopyPixelOperation.SourceCopy);
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(shot, destLogical, 0, 0, shot.Width, shot.Height, GraphicsUnit.Pixel);
        }
    }

    public static SnapshotOverlay FromScreen(Rectangle src)
    {
        Bitmap bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppRgb);
        try
        {
            using (var g = Graphics.FromImage(bmp))
                CopyScreenTo(g, src, new Rectangle(0, 0, src.Width, src.Height));
            return new SnapshotOverlay(bmp);
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    public static SnapshotOverlay FromWindow(IntPtr hwnd, Rectangle src)
    {
        Bitmap bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppRgb);
        try
        {
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr dc = g.GetHdc();
                bool ok;
                try { ok = PrintWindow(hwnd, dc, 2); }
                finally { g.ReleaseHdc(dc); }
                if (!ok) throw new InvalidOperationException("PrintWindow failed");
            }
            return new SnapshotOverlay(bmp);
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    /// <summary>从整窗抓图里裁出客户区，去掉标题栏/边框；返回独立的新覆盖层。</summary>
    public SnapshotOverlay Crop(Rectangle src)
    {
        if (frame == null || src.Width < 2 || src.Height < 2) return null;
        var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.DrawImage(frame, new Rectangle(0, 0, src.Width, src.Height), src, GraphicsUnit.Pixel);
        }
        return new SnapshotOverlay(bmp);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // f69：WS_EX_LAYERED + UpdateLayeredWindow 逐像素 alpha；不再用 TransparencyKey 色键
            //（色键边缘只能硬裁、会被洋红/白线污染，所以旧版才被迫铺不透明底图）。
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            if (ClickThrough) cp.ExStyle |= WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public void ShowNoActivate(Form owner)
    {
        Show();
        PushLayered();
        // Show() 后 DWM/owner 变化可能把分层窗口压到别的置顶窗后面（例如豆包工作台）。
        // 动画必须始终压在普通窗口之上，这里再明确抬一次 TOPMOST。
        try { SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | 0x0040); } catch { }
    }
    public void Follow(Form target) { }

    public void PrepareForAnimation(Rectangle canvas, Rectangle firstFrame, bool show = true)
    {
        PrepareForAnimation(canvas, firstFrame, show, false);
    }

    /// <summary>
    /// f69：动画覆盖层改成逐像素 alpha 的透明画布，只画「正在缩放/移动的那张快照帧」，
    /// 帧以外的像素 alpha=0 —— 后面的 DSH 窗口/桌面完全不被覆盖，保持实时清晰。
    /// <para>
    /// 旧版（f64/f65）在 opaque=true 时先抓一张 canvas 大小的屏幕底图铺满整块画布：本进程是
    /// DPI-unaware，150% 缩放机上底图被「物理抓屏 → 缩回逻辑 → DWM 再放大 1.5 倍」二次重采样，
    /// 整块区域发糊，而且 canvas 边界（比实时背景糊一截）就是用户看到的那个矩形「框」。
    /// 现在完全不抓底图，也不动后面的屏幕。
    /// </para>
    /// opaque 参数保留仅为兼容调用点，已无实际作用（始终按逐像素 alpha 合成）。
    /// </summary>
    public void PrepareForAnimation(Rectangle canvas, Rectangle firstFrame, bool show, bool opaque)
    {
        if (canvas.Width < 2 || canvas.Height < 2 || firstFrame.Width < 2 || firstFrame.Height < 2) return;
        canvasRect = canvas;
        drawAbs = firstFrame;
        revealStripAbs = Rectangle.Empty;
        Bounds = canvas;
        if (show && !Visible) ShowNoActivate(null);
        RenderAndPush();
    }

    public void SetFrameRect(Rectangle abs, int radius = 0)
    {
        if (abs.Width < 2 || abs.Height < 2) return;
        drawAbs = abs;
        cornerRadius = Math.Max(0, radius);
        // 直接重绘 + UpdateLayeredWindow：整张画布每帧清成透明再画新帧，不存在局部无效区的残影/缺帧。
        RenderAndPush();
    }

    /// <summary>
    /// f69：标题栏卷帘。旧版用窗口 Region 把这条矩形从画布里裁掉；逐像素 alpha 下
    /// 改为在渲染时把这块区域排除在帧绘制之外（透明），下面真实的标题栏自然透出来。
    /// </summary>
    public void SetRevealStrip(Rectangle stripAbs)
    {
        try
        {
            if (!IsHandleCreated || canvasRect.Width < 2 || canvasRect.Height < 2) return;
            revealStripAbs = stripAbs;
            RenderAndPush();
        }
        catch { }
    }

    /// <summary>还原整块画布（清掉卷帘留下的裁剪区）。</summary>
    public void ClearReveal()
    {
        try
        {
            if (revealStripAbs.IsEmpty) return;
            revealStripAbs = Rectangle.Empty;
            if (Visible) RenderAndPush();
        }
        catch { }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    bool EnsureSurface(int w, int h)
    {
        if (w < 1 || h < 1) return false;
        if (surfW == w && surfH == h && frameG != null && dibBits != IntPtr.Zero) return true;
        ReleaseSurface();
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        try
        {
            memDc = CreateCompatibleDC(screen);
            if (memDc != IntPtr.Zero)
            {
                var bi = new BITMAPINFOHEADER();
                bi.biSize = 40;
                bi.biWidth = w;
                bi.biHeight = -h;          // 负高度 = top-down
                bi.biPlanes = 1;
                bi.biBitCount = 32;
                bi.biCompression = 0;      // BI_RGB
                IntPtr bits;
                IntPtr hbm = CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
                if (hbm != IntPtr.Zero && bits != IntPtr.Zero)
                {
                    dibHbm = hbm;
                    dibBits = bits;
                    SelectObject(memDc, dibHbm);
                    // 32bpp 预乘 alpha（PArgb）：GDI+ 直接画进 DIB 内存，ULW 读同一块
                    frameBmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, dibBits);
                    frameG = Graphics.FromImage(frameBmp);
                    surfW = w; surfH = h;
                }
            }
        }
        catch { }
        finally { ReleaseDC(IntPtr.Zero, screen); }
        if (surfW != w || surfH != h || frameG == null || dibBits == IntPtr.Zero)
        {
            ReleaseSurface();
            return false;
        }
        return true;
    }

    void ReleaseSurface()
    {
        try { if (frameG != null) { frameG.Dispose(); frameG = null; } } catch { }
        try { if (frameBmp != null) { frameBmp.Dispose(); frameBmp = null; } } catch { }
        try { if (memDc != IntPtr.Zero) { DeleteDC(memDc); memDc = IntPtr.Zero; } } catch { }
        try { if (dibHbm != IntPtr.Zero) { DeleteObject(dibHbm); dibHbm = IntPtr.Zero; } } catch { }
        dibBits = IntPtr.Zero;
        surfW = 0; surfH = 0;
    }

    void RenderAndPush()
    {
        if (!IsHandleCreated) return;
        int w = canvasRect.Width, h = canvasRect.Height;
        if (w < 2 || h < 2) return;
        if (!EnsureSurface(w, h)) return;
        try
        {
            frameG.ResetClip();
            frameG.Clear(Color.Transparent);
            if (frame != null && !drawAbs.IsEmpty && drawAbs.Width > 1 && drawAbs.Height > 1)
            {
                int x = drawAbs.X - canvasRect.X, y = drawAbs.Y - canvasRect.Y;
                var dest = new Rectangle(x, y, Math.Max(2, drawAbs.Width), Math.Max(2, drawAbs.Height));
                frameG.InterpolationMode = InterpolationMode.HighQualityBilinear;
                frameG.PixelOffsetMode = PixelOffsetMode.HighQuality;
                frameG.SmoothingMode = SmoothingMode.AntiAlias;
                // 先按画布全集裁剪；标题栏卷帘时挖掉落帘条带（该条带保持全透明，露出下面的真实标题栏）
                using (var clip = new Region(new Rectangle(0, 0, w, h)))
                {
                    if (!revealStripAbs.IsEmpty)
                    {
                        var cut = Rectangle.Intersect(
                            new Rectangle(revealStripAbs.X - canvasRect.X, revealStripAbs.Y - canvasRect.Y,
                                          revealStripAbs.Width, revealStripAbs.Height),
                            new Rectangle(0, 0, w, h));
                        if (cut.Width > 0 && cut.Height > 0 && !(cut.Width >= w && cut.Height >= h))
                            clip.Exclude(cut);
                    }
                    frameG.SetClip(clip, CombineMode.Replace);
                }
                if (cornerRadius > 0)
                {
                    using (var path = RoundedRect(dest, Math.Min(cornerRadius, Math.Min(dest.Width, dest.Height) / 2)))
                        frameG.SetClip(path, CombineMode.Intersect);
                }
                frameG.DrawImage(frame, dest);
                frameG.ResetClip();
            }
            frameG.Flush(FlushIntention.Sync);
        }
        catch { }
        PushLayered();
    }

    void PushLayered()
    {
        if (!IsHandleCreated || memDc == IntPtr.Zero || surfW < 2 || surfH < 2) return;
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return;
        try
        {
            var dst = new POINT(); dst.X = canvasRect.X; dst.Y = canvasRect.Y;
            var src = new POINT(); src.X = 0; src.Y = 0;
            var size = new SIZE2(); size.CX = surfW; size.CY = surfH;
            var blend = new BLEND(); blend.Op = 0; blend.Flags = 0; blend.Alpha = 255; blend.Format = 1;
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        }
        catch { }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    static GraphicsPath RoundedRect(Rectangle r, int rad)
    {
        var path = new GraphicsPath();
        if (rad <= 0) { path.AddRectangle(r); return path; }
        int d = rad * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dismiss()
    {
        // 先 Hide 再清状态：反过来的话会有一帧把整张冻结画面重新盖到标题栏上。
        try { Hide(); } catch { }
        try { revealStripAbs = Rectangle.Empty; } catch { }
        try { Close(); } catch { }
    }

    public bool LooksBlank()
    {
        if (frame == null) return true;
        int lit = 0;
        for (int gy = 1; gy <= 8; gy++)
            for (int gx = 1; gx <= 8; gx++)
            {
                var c = frame.GetPixel(frame.Width * gx / 10, frame.Height * gy / 10);
                if (c.R + c.G + c.B > 30) lit++;
            }
        return lit < 2;
    }

    public void SavePng(string path)
    {
        try { if (frame != null) frame.Save(path, System.Drawing.Imaging.ImageFormat.Png); } catch { }
    }

    /// <summary>抓图预览用：返回当前帧的独立副本，调用方负责释放。</summary>
    public Bitmap FrameCopy()
    {
        return frame == null ? null : new Bitmap(frame);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { ReleaseSurface(); } catch { }
            if (frame != null) { frame.Dispose(); frame = null; }
        }
        base.Dispose(disposing);
    }
}

class MiniOverlay : Form
{
    public Form Target;
    public Rectangle Area;
    bool hover, dragging, pressing;
    int hot = -1;
    Point grabCursor, grabWin;
    Rectangle btnX, btnPlus;
    const int Btn = 28, Gap = 10, Edge = 10;

    public MiniOverlay(Form target)
    {
        Target = target;
        Owner = target;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        Size = new Size(448, 252);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BuildButtons();
    }

    void BuildButtons()
    {
        btnX = new Rectangle(Width - Edge - Btn, Edge, Btn, Btn);
        btnPlus = new Rectangle(btnX.Left - Gap - Btn, Edge, Btn, Btn);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00080000; // NOACTIVATE | TOOLWINDOW | LAYERED
            return cp;
        }
    }

    public void Follow()
    {
        if (Target == null || Target.IsDisposed) return;
        var b = Target.Bounds;
        if (Bounds != b || Width != Target.Width)
        {
            SetBounds(b.X, b.Y, b.Width, b.Height);
            BuildButtons();
            try
            {
                using (var path = Round(new Rectangle(0, 0, Width, Height), 10))
                    Region = new Region(path);
            }
            catch { }
            Render();
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        hover = true;
        Render();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (dragging) return;
        hover = false; hot = -1;
        Cursor = Cursors.Default;
        Render();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            Cursor = Cursors.SizeAll;
            var cur = Cursor.Position;
            int nx = grabWin.X + (cur.X - grabCursor.X);
            int ny = grabWin.Y + (cur.Y - grabCursor.Y);
            var want = new Rectangle(nx, ny, Target.Width, Target.Height);
            if (!Area.IsEmpty)
            {
                int maxX = Math.Max(Area.Left, Area.Right - want.Width);
                int maxY = Math.Max(Area.Top, Area.Bottom - want.Height);
                nx = Math.Min(Math.Max(nx, Area.Left), maxX);
                ny = Math.Min(Math.Max(ny, Area.Top), maxY);
            }
            Target.SetBounds(nx, ny, Target.Width, Target.Height);
            Follow();
            return;
        }
        int h = Hit(e.Location);
        Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
        if (h != hot) { hot = h; Render(); }
        if (!hover) { hover = true; Render(); }
    }

    int Hit(Point p)
    {
        if (btnPlus.Contains(p)) return 1;
        if (btnX.Contains(p)) return 0;
        return -1;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        hot = Hit(e.Location);
        if (hot >= 0) { pressing = true; Cursor = Cursors.Hand; Render(); return; }
        dragging = true;
        Cursor = Cursors.SizeAll;
        grabCursor = Cursor.Position;
        grabWin = Target.Location;
        Capture = true;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        bool clicked = pressing;
        int which = hot;
        pressing = false;
        if (dragging)
        {
            dragging = false; Capture = false; Cursor = Cursors.Default;
            try { P.CommitMiniDrag(); } catch { }
            return;
        }
        if (clicked)
        {
            hot = Hit(e.Location);
            if (hot == which && which == 0) P.CloseMini();
            else if (hot == which && which == 1) P.ExpandMini();
            Render();
        }
    }

    static GraphicsPath Round(Rectangle r, int rad)
    {
        var path = new GraphicsPath();
        int d = rad * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Render()
    {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
        using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Transparent);
                // 只在圆角矩形里放一层 alpha=1 的底：整块都吃鼠标，四个角透出去
                using (var shape = Round(new Rectangle(0, 0, Width, Height), 10))
                using (var mb = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                    g.FillPath(mb, shape);
                if (hover)
                {
                    DrawButton(g, btnPlus, 1);
                    DrawButton(g, btnX, 0);
                }
            }
            Blit(bmp);
        }
    }

    void DrawButton(Graphics g, Rectangle r, int kind)
    {
        bool on = hot == kind;
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        var state = g.Save();
        float scale = on ? 1.06f : 1f;
        g.TranslateTransform(cx, cy);
        g.ScaleTransform(scale, scale);
        g.TranslateTransform(-cx, -cy);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        Action<Pen> glyph = (pen) =>
        {
            if (kind == 0)
            {
                float s = 6.8f;
                g.DrawLine(pen, cx - s, cy - s, cx + s, cy + s);
                g.DrawLine(pen, cx - s, cy + s, cx + s, cy - s);
            }
            else
            {
                // 四角括号：比双斜箭头更对称、更像系统全屏图标
                float a = 7.0f, l = 4.8f;
                g.DrawLines(pen, new[] { new PointF(cx - a + l, cy - a), new PointF(cx - a, cy - a), new PointF(cx - a, cy - a + l) });
                g.DrawLines(pen, new[] { new PointF(cx + a - l, cy - a), new PointF(cx + a, cy - a), new PointF(cx + a, cy - a + l) });
                g.DrawLines(pen, new[] { new PointF(cx - a + l, cy + a), new PointF(cx - a, cy + a), new PointF(cx - a, cy + a - l) });
                g.DrawLines(pen, new[] { new PointF(cx + a - l, cy + a), new PointF(cx + a, cy + a), new PointF(cx + a, cy + a - l) });
            }
        };

        // 极淡的深色投影只负责在浅色壁纸上托一下，不再有难看的白色描边/底板
        var shadowState = g.Save();
        g.TranslateTransform(1.0f, 1.0f);
        using (var shadow = new Pen(Color.FromArgb(52, 0, 0, 0), 3.0f))
        {
            shadow.StartCap = LineCap.Round; shadow.EndCap = LineCap.Round; shadow.LineJoin = LineJoin.Round;
            glyph(shadow);
        }
        g.Restore(shadowState);

        using (var pen = new Pen(Color.FromArgb(255, 255, 255, 255), 2.6f))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
            glyph(pen);
        }
        g.Restore(state);
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE2 { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE2 size, IntPtr srcDc, ref POINT src, int key, ref BLEND blend, int flags);

    void Blit(Bitmap bmp)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr mem = CreateCompatibleDC(screen);
        IntPtr hb = bmp.GetHbitmap(Color.FromArgb(0));
        IntPtr old = SelectObject(mem, hb);
        var dst = new POINT { X = Left, Y = Top };
        var src = new POINT { X = 0, Y = 0 };
        var size = new SIZE2 { CX = Width, CY = Height };
        var blend = new BLEND { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
        UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
        SelectObject(mem, old);
        DeleteObject(hb);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
    }
}


/// <summary>
/// f54：虚拟鼠标光标覆盖层 —— 宿主 form 的 owned 分层子窗口，只覆盖 Target 的**客户区**
/// （不含标题栏）。WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：
///   · LAYERED      逐像素 alpha（UpdateLayeredWindow）
///   · TRANSPARENT  鼠标穿透：点它等于点下面的窗口（不参与命中测试，不吞 vd_* 注入）
///   · NOACTIVATE   永不抢焦点（+ ShowWithoutActivation）
///   · TOOLWINDOW   不进 Alt+Tab
/// 绝不独立 topmost、绝不画到 Target 客户区之外（交接文档 §8 第 1 条铁律）。
/// 骨架复用 MiniOverlay（同款 UpdateLayeredWindow 通路），但改成「复用 DIB 画布」：
/// 位图/Graphics/内存 DC 只在尺寸变化时重建：每帧零位图/零 GDI 句柄/零 DC 分配（Draw 的闭包约 100B）。
/// </summary>
class CursorOverlay : Form
{
    public Form Target;

    // 比例：true = 等比居中（SmartSizing 行为，默认）；false = 两轴独立拉伸。
    // 真机若实测 SmartSizing 是「拉伸铺满」，只改这一行即可（设计 §2.3）。
    static bool UniformScale = true;

    int desktopW = 1, desktopH = 1;
    bool scaleValid;
    float scaleX = 1f, scaleY = 1f, offX, offY;
    float uiScale = 1f;
    // f57：未经 0.6~1.5 夹紧的真实缩放（UpdateScale 里的 sc = min(客户区/桌面)）。
    // 光标本体尺寸跟它走：大窗 640×360 显示 1920×1080 → 0.333 → 32*0.333 ≈ 11px。
    float realScale = 1f;

    // ---- 离屏画布（DIB section 支撑的 Bitmap：每帧只 Clear + 画 + UpdateLayeredWindow）----
    Bitmap frameBmp;
    Graphics frameG;
    IntPtr memDc, dibHbm, dibBits;
    int surfW, surfH;
    // f56：.cur 图标的中转画布（32bpp PArgb），DrawIconEx → AlphaBlend → 复用主 DIB 的 ULW 通路
    Bitmap iconBmp;
    Graphics iconG;
    int iconSurf;

    public CursorOverlay(Form target)
    {
        Target = target;
        Owner = target;                                // owned：随 owner 显隐/最小化/关闭
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;                       // 只用 ULW 出图，BackColor 不参与
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // NOACTIVATE 0x08000000 | TOOLWINDOW 0x80 | LAYERED 0x00080000 | TRANSPARENT 0x20
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00080000 | 0x00000020;
            return cp;
        }
    }

    /// <summary>子会话桌面分辨率（坐标域 = vd_* 原始像素 = 截图 dw/dh）。</summary>
    public void SetDesktop(int dw, int dh)
    {
        if (dw < 1) dw = 1;
        if (dh < 1) dh = 1;
        if (dw == desktopW && dh == desktopH) return;
        desktopW = dw; desktopH = dh;
        scaleValid = false;
    }

    public float UiScale { get { return uiScale; } }

    /// <summary>f57：真实显示缩放（不夹 0.6~1.5）。光标本体的显示尺寸按它换算。</summary>
    public float RealScale
    {
        get
        {
            if (!scaleValid) UpdateScale();
            return realScale;
        }
    }

    /// <summary>桌面像素 → 覆盖层客户区坐标（mini / big 共用同一套 min() + 居中公式）。</summary>
    public PointF ToLayer(float x, float y)
    {
        if (!scaleValid) UpdateScale();
        return new PointF(offX + x * scaleX, offY + y * scaleY);
    }

    /// <summary>几何跟随：Target 客户区（PointToScreen(Empty) + ClientSize）变了才 SetBounds。</summary>
    public void Follow()
    {
        try
        {
            if (IsDisposed || Target == null || Target.IsDisposed || !Target.IsHandleCreated) return;
            if (!IsHandleCreated) return;
            Size cs = Target.ClientSize;
            if (cs.Width < 2 || cs.Height < 2) return;
            Point origin = Target.PointToScreen(Point.Empty);
            if (Left != origin.X || Top != origin.Y || Width != cs.Width || Height != cs.Height)
            {
                SetBounds(origin.X, origin.Y, cs.Width, cs.Height);
                scaleValid = false;
            }
            if (!scaleValid) UpdateScale();
        }
        catch { }
    }

    void UpdateScale()
    {
        int cw = ClientSize.Width, ch = ClientSize.Height;
        int dw = desktopW > 0 ? desktopW : 1;
        int dh = desktopH > 0 ? desktopH : 1;
        if (cw < 1) cw = 1;
        if (ch < 1) ch = 1;
        if (UniformScale)
        {
            float s = Math.Min(cw / (float)dw, ch / (float)dh);   // 等比（SmartSizing）
            scaleX = s; scaleY = s;
        }
        else
        {
            scaleX = cw / (float)dw;                              // 两轴独立（拉伸铺满）
            scaleY = ch / (float)dh;
        }
        offX = (cw - dw * scaleX) / 2f;                           // 等比时 = 居中留黑边
        offY = (ch - dh * scaleY) / 2f;
        float sc = Math.Min(scaleX, scaleY);
        // f57：夹紧前的真实缩放留给光标本体算显示尺寸（CursorAnim.CursorTargetPx）。
        // sc 恒 > 0（cw/ch/dw/dh 下限均为 1），这里再加一道保险，绝不传 0 出去。
        realScale = sc > 0f ? sc : 1f;
        uiScale = sc < 0.6f ? 0.6f : (sc > 1.5f ? 1.5f : sc);     // 绘制倍率夹紧：mini 上也看得见
        scaleValid = true;
    }

    /// <summary>画一帧：清空 → 调用方绘制 → UpdateLayeredWindow（DIB 画布复用：每帧零位图/零 GDI 句柄/零 DC 分配）。
    /// 名字避开 Control.Paint 事件，绝不遮蔽基类成员。</summary>
    public bool PaintFrame(Action<Graphics> draw)
    {
        if (IsDisposed || !IsHandleCreated || draw == null) return false;
        if (!scaleValid) UpdateScale();
        if (!EnsureSurface()) return false;
        try
        {
            frameG.Clear(Color.Transparent);
            draw(frameG);
            frameG.Flush(FlushIntention.Sync);
        }
        catch { return false; }
        Blit();
        return true;
    }

    bool EnsureSurface()
    {
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w < 1 || h < 1) return false;
        if (surfW == w && surfH == h && frameG != null && dibBits != IntPtr.Zero) return true;
        ReleaseSurface();
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        try
        {
            memDc = CreateCompatibleDC(screen);
            if (memDc != IntPtr.Zero)
            {
                var bi = new BITMAPINFOHEADER();
                bi.biSize = 40;
                bi.biWidth = w;
                bi.biHeight = -h;          // 负高度 = top-down（第 0 行在上）
                bi.biPlanes = 1;
                bi.biBitCount = 32;
                bi.biCompression = 0;      // BI_RGB
                IntPtr bits;
                IntPtr hbm = CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
                if (hbm != IntPtr.Zero && bits != IntPtr.Zero)
                {
                    dibHbm = hbm;
                    dibBits = bits;
                    SelectObject(memDc, dibHbm);
                    // 32bpp 预乘 alpha（PArgb）：GDI+ 直接画进 DIB 内存，ULW 读同一块
                    frameBmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, dibBits);
                    frameG = Graphics.FromImage(frameBmp);
                    frameG.SmoothingMode = SmoothingMode.AntiAlias;
                    frameG.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    frameG.Clear(Color.Transparent);
                    surfW = w; surfH = h;
                }
            }
        }
        catch { }
        finally { ReleaseDC(IntPtr.Zero, screen); }
        if (surfW != w || surfH != h || frameG == null || dibBits == IntPtr.Zero)
        {
            ReleaseSurface();
            return false;
        }
        return true;
    }

    void ReleaseSurface()
    {
        // 顺序：先释放包在 DIB 内存上的 GDI+ 对象，再删 DC（自动反选），最后删位图
        try { if (frameG != null) { frameG.Dispose(); frameG = null; } } catch { }
        try { if (frameBmp != null) { frameBmp.Dispose(); frameBmp = null; } } catch { }
        try { if (iconG != null) { iconG.Dispose(); iconG = null; } } catch { }
        try { if (iconBmp != null) { iconBmp.Dispose(); iconBmp = null; } } catch { }
        iconSurf = 0;
        try { if (memDc != IntPtr.Zero) { DeleteDC(memDc); memDc = IntPtr.Zero; } } catch { }
        try { if (dibHbm != IntPtr.Zero) { DeleteObject(dibHbm); dibHbm = IntPtr.Zero; } } catch { }
        dibBits = IntPtr.Zero;
        surfW = 0; surfH = 0;
    }

    /// <summary>f56：把真实 .cur 光标画进 layered 窗体的 32bpp 主画布。
    /// DrawIconEx 保留 .cur 的 alpha；再用 AlphaBlend(AC_SRC_ALPHA) 施加淡出 alpha，
    /// 沿已有 UpdateLayeredWindow / Blit 通路上屏（不引入 topmost、不改点击穿透）。
    /// f57：size 现在是「目标显示像素」（8~48，见 CursorTargetPx），不是源帧尺寸 ——
    /// DrawIconEx 的 cx/cy 传 size/size，把选中的 32/48/64 源帧缩到目标尺寸；
    /// 中转位图也按 size 重建，缩小时不会失真、放大时不会溢出箭头框。</summary>
    public void DrawCursorIcon(IntPtr hCursor, int size, int x, int y, float alpha)
    {
        if (hCursor == IntPtr.Zero || frameG == null || size < 8) return;
        try
        {
            if (iconBmp == null || iconSurf != size)
            {
                if (iconG != null) { iconG.Dispose(); iconG = null; }
                if (iconBmp != null) { iconBmp.Dispose(); iconBmp = null; }
                iconBmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
                iconG = Graphics.FromImage(iconBmp);
                iconSurf = size;
            }
            iconG.Clear(Color.Transparent);
            iconG.Flush(FlushIntention.Sync);
            // 同步 GDI+ 状态后借用 HDC 给 GDI 的 DrawIconEx / AlphaBlend（同一次借出内使用）。
            IntPtr srcDc = iconG.GetHdc();
            try
            {
                // f57：cx/cy = size/size（原来传 0 = 按系统光标尺寸原样画，尺寸不可控）。
                // 源帧（32/48/64）在这里被缩到目标显示像素，缩小时是降采样，不发虚。
                DrawIconEx(srcDc, 0, 0, hCursor, size, size, 0, IntPtr.Zero, DI_NORMAL);
                frameG.Flush(FlushIntention.Sync);
                IntPtr dstDc = frameG.GetHdc();
                try
                {
                    BLENDFUNCTION bf = new BLENDFUNCTION();
                    bf.BlendOp = 0; bf.BlendFlags = 0; bf.AlphaFormat = 1; // AC_SRC_ALPHA
                    int a = (int)Math.Round(255.0 * (alpha < 0f ? 0f : (alpha > 1f ? 1f : alpha)));
                    bf.SourceConstantAlpha = (byte)(a < 0 ? 0 : (a > 255 ? 255 : a));
                    AlphaBlend(dstDc, x, y, size, size, srcDc, 0, 0, size, size, bf);
                }
                finally { frameG.ReleaseHdc(dstDc); }
            }
            finally { iconG.ReleaseHdc(srcDc); }
        }
        catch { }
    }

    void Blit()
    {
        if (memDc == IntPtr.Zero || dibBits == IntPtr.Zero || !IsHandleCreated) return;
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return;
        try
        {
            var dst = new POINT(); dst.X = Left; dst.Y = Top;
            var src = new POINT(); src.X = 0; src.Y = 0;
            var size = new SIZE2(); size.CX = surfW; size.CY = surfH;
            var blend = new BLEND(); blend.Op = 0; blend.Flags = 0; blend.Alpha = 255; blend.Format = 1;
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        }
        catch { }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    protected override void Dispose(bool disposing)
    {
        try { ReleaseSurface(); } catch { }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE2 { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE2 size, IntPtr srcDc, ref POINT src, int key, ref BLEND blend, int flags);
    // f56：真实 .cur 绘制（DI_NORMAL=0x0003 = IMAGE|MASK；AC_SRC_ALPHA=0x01）
    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon,
        int cxWidth, int cyWidth, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);
    [DllImport("msimg32.dll")] static extern bool AlphaBlend(IntPtr hdcDest, int xDest, int yDest,
        int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, BLENDFUNCTION blend);
    const uint DI_NORMAL = 0x0003;
}













































