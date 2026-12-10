// Desktop icon layer for the virtual second display.
//
// Windows only paints desktop icons on the primary monitor, so the Parsec VDD
// screen comes up with a bare wallpaper. This process puts a transparent,
// never-activating window over that screen's work area and draws the real
// Desktop items (user + public) with their real shell icons; double-click runs
// them, and the launched window is moved onto this screen so the click does not
// silently open things on the user's own monitor.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        bool created;
        using (var mutex = new Mutex(true, "dsh-deskicons-layer", out created))
        {
            if (!created) return;
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new IconLayer());
        }
    }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
}

// Windows shows the notification area (network, volume, input, clock) only on the
// primary taskbar. The second screen gets a live copy of that strip instead: a
// click-through, never-activating window pinned over its bottom-right corner,
// refreshed from the real pixels of the primary taskbar. It is a mirror — the
// icons look right and the time ticks, but clicking them hits the secondary
// taskbar underneath, not the primary flyouts.
class TrayMirror : Form
{
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);

    readonly Rectangle src;
    readonly Bitmap bmp;
    readonly System.Windows.Forms.Timer timer;

    public TrayMirror(Screen second)
    {
        Screen first = Screen.PrimaryScreen;
        /* Stop short of the clock: the second taskbar draws its own, and copying
           the primary's on top of it produced a doubled, ghosted time. Only the
           icon cluster is mirrored. */
        const int clock = 86;
        int width = Math.Min(600, Math.Max(240, first.Bounds.Width / 4));
        int height = Math.Max(28, first.Bounds.Bottom - first.WorkingArea.Bottom);
        src = new Rectangle(first.Bounds.Right - clock - width, first.Bounds.Bottom - height, width, height);
        bmp = new Bitmap(width, height);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(second.Bounds.Right - clock - width, second.Bounds.Bottom - height, width, height);
        TopMost = true;
        Text = "DSH 托盘镜像";

        timer = new System.Windows.Forms.Timer();
        timer.Interval = 1000;
        timer.Tick += (s, e) => Sample();
        timer.Start();
        Sample();
    }

    void Sample()
    {
        try
        {
            /* A straight copy. Keying the taskbar's own background out of it was
               tried and made it worse: the bar is a gradient over the wallpaper,
               so the key ate parts of the icons instead of the seam. */
            using (Graphics g = Graphics.FromImage(bmp))
                g.CopyFromScreen(src.X, src.Y, 0, 0, src.Size);
            Invalidate();
        }
        catch { }
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(bmp, 0, 0);
    }
}

// Clock and date for the second screen's corner. Windows does draw its own clock
// there, but it is the smallest, dimmest element of the taskbar; this puts the
// same information back at a readable size, drawn rather than copied, so nothing
// flickers with the wallpaper.
class ClockOverlay : Form
{
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);

    readonly System.Windows.Forms.Timer timer;

    public ClockOverlay(Screen second)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(second.Bounds.Right - 210, second.Bounds.Bottom - 46, 210, 46);
        TopMost = true;
        BackColor = Color.FromArgb(1, 2, 3);
        TransparencyKey = Color.FromArgb(1, 2, 3);
        DoubleBuffered = true;

        timer = new System.Windows.Forms.Timer();
        timer.Interval = 5000;
        timer.Tick += (s, e) => Invalidate();
        timer.Start();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        DateTime now = DateTime.Now;
        using (var f1 = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Point))
        using (var f2 = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point))
        using (var white = new SolidBrush(Color.White))
        using (var grey = new SolidBrush(Color.FromArgb(235, 235, 235)))
        using (var sf = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Near })
        {
            g.DrawString(now.ToString("HH:mm"), f1, white, new RectangleF(0, 3, Width - 14, 24), sf);
            g.DrawString(now.ToString("yyyy/M/d"), f2, grey, new RectangleF(0, 25, Width - 14, 18), sf);
        }
    }
}

class IconLayer : Form
{
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;

    const uint SHGFI_ICON = 0x000000100;
    const uint SHGFI_LARGEICON = 0x000000000;
    const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    /* Right click on this screen's wallpaper never reaches the shell: an animated
       wallpaper (Wallpaper Engine) owns the surface behind these icons and eats
       the message, so Windows' own desktop menu cannot open there. The hook below
       watches for a right button release over this screen and, only when the
       point belongs to the wallpaper rather than to a real app window, shows a
       menu of its own. */
    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr extra; }
    delegate IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, MouseProc proc, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int max);
    [DllImport("shell32.dll")] static extern void SHChangeNotify(int eventId, uint flags, IntPtr a, IntPtr b);

    const int WH_MOUSE_LL = 14;
    const int WM_RBUTTONUP = 0x0205;
    const int WM_LBUTTONUP = 0x0202;

    IntPtr mouseHook;
    MouseProc mouseProc;
    DateTime lastMenuAt = DateTime.MinValue;

    delegate bool EnumProc(IntPtr h, IntPtr data);

    static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

    class Item
    {
        public string Path;
        public string Label;
        public Bitmap Icon;
        public Rectangle Cell;
    }

    readonly Screen screen;
    readonly List<Item> items = new List<Item>();
    readonly Color key = Color.FromArgb(1, 2, 3);
    readonly Font font = new Font("Segoe UI", 8.25f, FontStyle.Regular, GraphicsUnit.Point);
    readonly FileSystemWatcher[] watchers;
    readonly System.Windows.Forms.Timer refreshTimer;
    int selected = -1;
    DateTime lastLaunch = DateTime.MinValue;

    public IconLayer()
    {
        Screen pick = null;
        // The virtual monitor is plugged a moment before this process starts, but
        // not always before it: wait for a non-primary screen instead of giving up
        // on the first look, otherwise the icons silently never appear.
        for (int attempt = 0; attempt < 150 && pick == null; attempt++)
        {
            foreach (Screen s in Screen.AllScreens) { if (!s.Primary) { pick = s; break; } }
            if (pick == null) Thread.Sleep(200);
        }
        if (pick == null) { Environment.Exit(0); return; }
        screen = pick;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = screen.WorkingArea;
        BackColor = key;
        TransparencyKey = key;
        DoubleBuffered = true;
        Text = "DSH 桌面图标层";

        refreshTimer = new System.Windows.Forms.Timer();
        refreshTimer.Interval = 400;
        refreshTimer.Tick += (s, e) => { refreshTimer.Stop(); Reload(); };

        var list = new List<FileSystemWatcher>();
        foreach (string dir in DesktopDirs())
        {
            try
            {
                var w = new FileSystemWatcher(dir);
                w.IncludeSubdirectories = false;
                w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite;
                FileSystemEventHandler bump = (s, e) => { try { refreshTimer.Stop(); refreshTimer.Start(); } catch { } };
                w.Created += bump; w.Deleted += bump; w.Renamed += (s, e) => { try { refreshTimer.Stop(); refreshTimer.Start(); } catch { } };
                w.EnableRaisingEvents = true;
                list.Add(w);
            }
            catch { }
        }
        watchers = list.ToArray();

        SystemEvents.DisplaySettingsChanged += (s, e) => { try { Bounds = screen.WorkingArea; Reload(); } catch { } };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        // Clicks must not take foreground away from whatever the user is doing on
        // the main screen.
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
        /* The wallpaper underneath is Wallpaper Engine: it swallows every mouse
           message aimed at the desktop, so right-click refresh, rubber-band
           selection and drop-on-desktop never reached the shell. This window
           therefore takes the whole screen and implements those gestures itself
           instead of pretending to be transparent and hoping the shell answers. */
        if (m.Msg == 0x0084) // WM_NCHITTEST
        {
            m.Result = (IntPtr)1; // HTCLIENT
            return;
        }
        base.WndProc(ref m);
    }

    static IEnumerable<string> DesktopDirs()
    {
        string user = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrEmpty(user)) yield return user;
        if (!string.IsNullOrEmpty(common) && !string.Equals(common, user, StringComparison.OrdinalIgnoreCase)) yield return common;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Reload();
        // Sit under every real window: this is wallpaper furniture, not a window.
        SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        /* The tray mirror that used to be pinned here fought with the animated
           wallpaper and could not be clicked anyway (Windows keeps the real
           notification area on the primary taskbar). Removed rather than left
           flickering; the clock is drawn instead of copied. */
        try { new ClockOverlay(screen).Show(); } catch { }
        /* The panel clicks by teleporting the system pointer onto this screen and
           back; no WM_MOUSEMOVE follows the teleport home, so a hover halo used
           to stay lit on whatever icon was last touched. Poll the real pointer
           instead of trusting mouse messages. */
        var hoverTick = new System.Windows.Forms.Timer();
        hoverTick.Interval = 250;
        hoverTick.Tick += (s, args) =>
        {
            if (banding) return;
            if ((DateTime.Now - lastMsgAt).TotalMilliseconds < 1200) return;
            int hover = -1;
            try
            {
                Point p = Cursor.Position;
                if (screen.Bounds.Contains(p))
                {
                    Point local = PointToClient(p);
                    for (int i = 0; i < items.Count; i++)
                        if (items[i].Cell.Contains(local)) { hover = i; break; }
                }
            }
            catch { }
            if (hover != hovered) { hovered = hover; Invalidate(); }
        };
        hoverTick.Start();
        mouseProc = OnMouseHook;
        mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mouseProc, IntPtr.Zero, 0);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
        base.OnFormClosed(e);
    }

    static string ClassOf(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(64);
        GetClassName(h, sb, 64);
        return sb.ToString();
    }

    IntPtr OnMouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && wParam == (IntPtr)WM_RBUTTONUP)
            {
                MSLLHOOKSTRUCT d = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                bool wp = screen.Bounds.Contains(d.pt.X, d.pt.Y) && PointIsWallpaper(d.pt);
                if (wp)
                {
                    Point at = new Point(d.pt.X, d.pt.Y);
                    BeginInvoke(new Action(() => ShowDesktopMenu(at)));
                }
            }
        }
        catch { }
        return CallNextHookEx(mouseHook, code, wParam, lParam);
    }

    // True only when nothing but the wallpaper (and this layer) sits under the point.
    bool PointIsWallpaper(POINT pt)
    {
        IntPtr under = WindowFromPoint(pt);
        string cls = under == IntPtr.Zero ? "" : ClassOf(under);
        if (under != Handle && cls != "WorkerW" && cls != "Progman" && cls != "SysListView32") return false;

        // A real window may still be above us in z-order; walk down and check.
        IntPtr h = GetForegroundWindow();
        while (h != IntPtr.Zero)
        {
            if (h != Handle && IsWindowVisible(h))
            {
                RECT r;
                if (GetWindowRect(h, out r) && pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom)
                {
                    string c = ClassOf(h);
                    if (c != "WorkerW" && c != "Progman" && c != "SysListView32" &&
                        c != "Shell_TrayWnd" && c != "Windows.UI.Core.CoreWindow") return false;
                }
            }
            h = GetWindow(h, 2); // GW_HWNDNEXT
        }
        return true;
    }

    void ShowDesktopMenu(Point at)
    {
        if ((DateTime.Now - lastMenuAt).TotalMilliseconds < 400) return;
        lastMenuAt = DateTime.Now;

        var menu = new ContextMenuStrip();
        menu.ShowImageMargin = false;
        Item hit = HitTest(PointToClient(at));
        if (hit != null)
        {
            menu.Items.Add("打开", null, (s, e) => Launch(hit.Path));
            menu.Items.Add("打开文件所在位置", null, (s, e) =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + hit.Path + "\""); } catch { }
                RefreshDesktop();
            });
            menu.Items.Add(new ToolStripSeparator());
        }
        menu.Items.Add("刷新", null, (s, e) => RefreshDesktop());
        menu.Items.Add("新建文件夹", null, (s, e) => NewFolder());
        menu.Show(at);
    }

    void RefreshDesktop()
    {
        // Handoff doc §1.1: the old SHChangeNotify(SHCNE_ASSOCCHANGED) was a
        // SYSTEM-WIDE broadcast — it refreshed the user's real primary desktop
        // instead of this faux icon layer (which has no shell view at all).
        // Reload() is all we need: it re-enumerates Desktop/CommonDesktop and
        // repaints THIS overlay only. Never touch the primary screen.
        Reload();
    }

    void NewFolder()
    {
        string dir = "";
        foreach (string d in DesktopDirs()) { dir = d; break; }
        for (int i = 1; i < 100; i++)
        {
            string path = System.IO.Path.Combine(dir, i == 1 ? "新建文件夹" : "新建文件夹 (" + i + ")");
            if (Directory.Exists(path) || File.Exists(path)) continue;
            try { Directory.CreateDirectory(path); Reload(); } catch { }
            return;
        }
    }

    void Reload()
    {
        foreach (Item it in items) { if (it.Icon != null) it.Icon.Dispose(); }
        items.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in DesktopDirs())
        {
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); } catch { continue; }
            foreach (string path in entries)
            {
                string name = System.IO.Path.GetFileName(path);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (!seen.Add(name)) continue;
                try
                {
                    FileAttributes attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0) continue;
                    items.Add(new Item { Path = path, Label = Label(name), Icon = LoadIcon(path, (attrs & FileAttributes.Directory) != 0) });
                }
                catch { }
            }
        }
        items.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.CurrentCultureIgnoreCase));
        LayoutIcons();
        Invalidate();
    }

    // Explorer hides the link extension; the label should read "微信", not "微信.lnk".
    static string Label(string name)
    {
        return name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
    }

    static Bitmap LoadIcon(string path, bool directory)
    {
        SHFILEINFO info = new SHFILEINFO();
        uint flags = SHGFI_ICON | SHGFI_LARGEICON;
        uint attrs = directory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        IntPtr result = SHGetFileInfo(path, attrs, ref info, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), flags);
        if (info.hIcon != IntPtr.Zero)
        {
            try
            {
                using (Icon icon = Icon.FromHandle(info.hIcon))
                {
                    Bitmap bmp = new Bitmap(48, 48);
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawIcon(icon, new Rectangle(0, 0, 48, 48));
                    }
                    return bmp;
                }
            }
            finally { DestroyIcon(info.hIcon); }
        }
        return null;
    }

    void LayoutIcons()
    {
        const int margin = 12, cellW = 92, cellH = 96;
        int usable = Math.Max(1, ClientSize.Height - margin * 2);
        int rows = Math.Max(1, usable / cellH);
        int x = margin, y = margin, row = 0;
        foreach (Item it in items)
        {
            it.Cell = new Rectangle(x, y, cellW, cellH);
            row++;
            if (row >= rows) { row = 0; y = margin; x += cellW; }
            else y += cellH;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        for (int i = 0; i < items.Count; i++)
        {
            Item it = items[i];
            Rectangle cell = it.Cell;
            if (i == selected || i == hovered || multi.Contains(i))
            {
                int alpha = (i == selected || multi.Contains(i)) ? 60 : 34;
                using (var back = new SolidBrush(Color.FromArgb(alpha, 90, 160, 230)))
                    g.FillRectangle(back, new Rectangle(cell.X + 6, cell.Y + 4, cell.Width - 12, cell.Height - 10));
                using (var pen = new Pen(Color.FromArgb(i == selected ? 150 : 70, 120, 180, 240)))
                using (var pen2 = new Pen(Color.FromArgb((i == selected || multi.Contains(i)) ? 150 : 70, 120, 180, 240)))
                    g.DrawRectangle(i == selected || multi.Contains(i) ? pen2 : pen, new Rectangle(cell.X + 6, cell.Y + 4, cell.Width - 12, cell.Height - 10));
            }
            if (it.Icon != null)
                g.DrawImage(it.Icon, cell.X + (cell.Width - 48) / 2, cell.Y + 6, 48, 48);
            Rectangle textRect = new Rectangle(cell.X + 2, cell.Y + 58, cell.Width - 4, 34);
            using (var shadow = new SolidBrush(Color.FromArgb(190, 0, 0, 0)))
            using (var brush = new SolidBrush(Color.White))
            {
                var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
                g.DrawString(it.Label, font, shadow, new RectangleF(textRect.X + 1, textRect.Y + 1, textRect.Width, textRect.Height), StringFormatFor(flags));
                g.DrawString(it.Label, font, brush, new RectangleF(textRect.X, textRect.Y, textRect.Width, textRect.Height), StringFormatFor(flags));
            }
        }
        if (banding)
        {
            Rectangle r = BandRect();
            using (var pen = new Pen(Color.FromArgb(210, 130, 185, 245), 1f))
            {
                g.DrawRectangle(pen, r);
            }
        }
    }

    Rectangle BandRect()
    {
        int x = Math.Min(bandStart.X, bandEnd.X);
        int y = Math.Min(bandStart.Y, bandEnd.Y);
        return new Rectangle(x, y, Math.Abs(bandEnd.X - bandStart.X), Math.Abs(bandEnd.Y - bandStart.Y));
    }

    bool banding;
    DateTime lastMsgAt = DateTime.MinValue;
    Point bandStart, bandEnd;
    readonly List<int> multi = new List<int>();

        static StringFormat StringFormatFor(TextFormatFlags flags)
    {
        var sf = new StringFormat();
        sf.Alignment = StringAlignment.Center;
        sf.LineAlignment = StringAlignment.Near;
        sf.Trimming = StringTrimming.EllipsisCharacter;
        sf.FormatFlags = StringFormatFlags.LineLimit;
        return sf;
    }

    Item HitTest(Point p)
    {
        foreach (Item it in items) if (it.Cell.Contains(p)) return it;
        return null;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        lastMsgAt = DateTime.Now;
        Item hit = HitTest(e.Location);
        int index = hit == null ? -1 : items.IndexOf(hit);
        if (hit == null && e.Button == MouseButtons.Left)
        {
            /* Empty desktop: start the selection rectangle the shell would have
               drawn. Wallpaper Engine swallows the real one, so this is it. */
            if ((ModifierKeys & Keys.Control) == 0) multi.Clear();
            banding = true;
            bandStart = bandEnd = e.Location;
            selected = -1;
            Invalidate();
            base.OnMouseDown(e);
            return;
        }
        if (index != selected) { selected = index; Invalidate(); }
        pressPoint = e.Location;
        pressItem = hit;
        dragging = false;
        /* Own double-click window instead of the shell's: clicks injected from the
           panel arrive as two atomic taps that can be 300-700 ms apart, which the
           system's default 500 ms double-click test drops. */
        if (hit != null && e.Button == MouseButtons.Left)
        {
            DateTime now = DateTime.Now;
            if (hit == lastHit && (now - lastHitAt).TotalMilliseconds < 900)
            {
                lastHit = null;
                Launch(hit.Path);
            }
            else { lastHit = hit; lastHitAt = now; }
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        lastMsgAt = DateTime.Now;
        if (banding)
        {
            bandEnd = e.Location;
            Invalidate();
            base.OnMouseMove(e);
            return;
        }
        /* Hover halo, the same affordance Explorer gives the user on their own
           desktop. Without it the icons look inert until they are pressed. */
        int hover = -1;
        for (int i = 0; i < items.Count; i++) if (items[i].Cell.Contains(e.Location)) { hover = i; break; }
        if (hover != hovered) { hovered = hover; Invalidate(); }

        if (pressItem != null && !dragging && e.Button == MouseButtons.Left && screen.Bounds.Contains(Cursor.Position))
        {
            int dx = e.X - pressPoint.X, dy = e.Y - pressPoint.Y;
            if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)
            {
                dragging = true;
                try
                {
                    var data = new DataObject(DataFormats.FileDrop, new string[] { pressItem.Path });
                    DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
                }
                catch { }
                pressItem = null;
                return;
            }
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            /* Clicks from the panel arrive as posted messages, so this window is
               the only one that ever sees them. Show the menu here instead of
               relying on the shell, which cannot be reached through the wallpaper. */
            ShowDesktopMenu(PointToScreen(e.Location));
            base.OnMouseUp(e);
            return;
        }
        if (banding)
        {
            banding = false;
            Rectangle band = BandRect();
            if (band.Width < 4 && band.Height < 4)
            {
                multi.Clear();
            }
            else
            {
                for (int i = 0; i < items.Count; i++)
                    if (items[i].Cell.IntersectsWith(band) && !multi.Contains(i)) multi.Add(i);
            }
            selected = -1;
            Invalidate();
        }
        base.OnMouseUp(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        if (hovered != -1) { hovered = -1; Invalidate(); }
        base.OnMouseLeave(e);
    }

    Item lastHit;
    DateTime lastHitAt = DateTime.MinValue;
    int hovered = -1;
    Point pressPoint;
    Item pressItem;
    bool dragging;

    protected override void OnDoubleClick(EventArgs e)
    {
        Item hit = HitTest(PointToClient(Cursor.Position));
        if (hit != null) Launch(hit.Path);
        base.OnDoubleClick(e);
    }

    void Launch(string path)
    {
        DateTime since = DateTime.Now;
        int self = Process.GetCurrentProcess().Id;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { return; }
        // Launch and move off the UI thread: the desktop must stay responsive.
        var worker = new Thread(() => MoveNewWindow(self, since));
        worker.IsBackground = true;
        worker.Start();
    }

    void MoveNewWindow(int self, DateTime since)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            Thread.Sleep(120);
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, data) =>
            {
                if (!IsWindowVisible(h)) return true;
                if (GetWindow(h, 4) != IntPtr.Zero) return true;      // GW_OWNER
                if (GetWindowTextLength(h) == 0) return true;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid == self) return true;
                try
                {
                    Process p = Process.GetProcessById((int)pid);
                    if (p.StartTime < since.AddSeconds(-2)) return true;
                }
                catch { return true; }
                found = h;
                return false;
            }, IntPtr.Zero);
            if (found != IntPtr.Zero)
            {
                Rectangle b = screen.WorkingArea;
                SetWindowPos(found, IntPtr.Zero, b.X + 80, b.Y + 60, Math.Min(1200, b.Width - 160), Math.Min(800, b.Height - 120), SWP_SHOWWINDOW);
                return;
            }
        }
    }
}


