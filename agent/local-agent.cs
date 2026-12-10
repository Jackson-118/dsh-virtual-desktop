using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

// local-agent — the "guest" for the machine's own second monitor.
//
// Speaks the same VD protocol as agent/guest-agent.ps1, but the desktop it
// drives is a real extended display of THIS Windows session (Parsec VDD), so the
// picture contains the user's own taskbar, tray and apps, and clicks land in the
// same shell the user is running.
//
//   hello  "VDHL" w h vx vy vw vh quality
//   frame  "VDFR" seq w h len <jpeg>
//   cursor "VDCU" x y visible down
//   cmd    "VDCT" len <json>
//   ack    "VDOK" id ok len <utf8>
public static class LocalAgent
{
    // ---------------------------------------------------------------- win32
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr hdc, int mode);

    const uint SRCCOPY = 0x00CC0020;
    const int COLORONCOLOR = 3;
    const int HALFTONE = 4;
    const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    // ---------------------------------------------------------------- input
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }
    [StructLayout(LayoutKind.Explicit)]
    public struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public HARDWAREINPUT hi;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint n, INPUT[] inputs, int size);

    const uint MOVE = 0x0001, LEFTDOWN = 0x0002, LEFTUP = 0x0004, RIGHTDOWN = 0x0008, RIGHTUP = 0x0010;
    const uint MIDDLEDOWN = 0x0020, MIDDLEUP = 0x0040, WHEEL = 0x0800, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000;
    const uint KEYUP = 0x0002, UNICODE = 0x0004;

    // ---------------------------------------------------------------- state
    static int MonX, MonY, MonW, MonH;
    static IntPtr MonHandle = IntPtr.Zero;
    static int LastX, LastY;
    static bool LastValid;
    /* The agent's own pointer, as opposed to the session pointer the human uses.
       Windows has one cursor per session, so "the other mouse" cannot exist as a
       real pointer: it is remembered here and drawn into the stream. Only `ai`
       commands move it, which is what keeps the two pointers distinct. */
    static int AiX = -1, AiY = -1;
    static bool AiVisible, AiDown;
    static string MonDevice = "";
    static int OutW = 1600, OutH = 900;
    static int Fps = 30, Quality = 75;
    static int Port = 47650;
    static string Host = "127.0.0.1";
    static volatile bool Stop;
    static TcpClient Client;
    static NetworkStream Stream;
    static readonly object WriteLock = new object();
    static int Seq;

    static readonly Dictionary<string, int> Vk = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        {"ctrl",17},{"control",17},{"shift",16},{"alt",18},{"win",0x5B},{"lwin",0x5B},{"rwin",0x5C},
        {"enter",13},{"return",13},{"esc",27},{"escape",27},{"tab",9},{"space",32},{"backspace",8},
        {"delete",46},{"insert",45},{"home",36},{"end",35},{"pageup",33},{"pagedown",34},
        {"up",38},{"down",40},{"left",37},{"right",39},{"printscreen",44},{"pause",19},
        {"capslock",20},{"numlock",144},{"scrolllock",145},{"apps",93},
        {"f1",112},{"f2",113},{"f3",114},{"f4",115},{"f5",116},{"f6",117},{"f7",118},{"f8",119},
        {"f9",120},{"f10",121},{"f11",122},{"f12",123},
        {"`",192},{"-",189},{"=",187},{"[",219},{"]",221},{"\\",220},{";",186},{"'",222},
        {",",188},{".",190},{"/",191}
    };

    public static int Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port": Port = int.Parse(args[++i]); break;
                case "--host": Host = args[++i]; break;
                case "--display": MonDevice = args[++i]; break;
                case "--width": OutW = int.Parse(args[++i]); break;
                case "--fps": Fps = Math.Max(1, Math.Min(60, int.Parse(args[++i]))); break;
                case "--quality": Quality = Math.Max(10, Math.Min(100, int.Parse(args[++i]))); break;
            }
        }
        try { SetProcessDPIAware(); } catch { }
        Out("start pid=" + Process.GetCurrentProcess().Id + " port=" + Port + " width=" + OutW + " fps=" + Fps + " q=" + Quality);

        Thread reader = null;
        while (!Stop)
        {
            if (!FindMonitor())
            {
                Out("waiting-for-second-monitor");
                Thread.Sleep(1500);
                continue;
            }
            try
            {
                Client = new TcpClient();
                Client.NoDelay = true;
                Client.Connect(Host, Port);
                Stream = Client.GetStream();
                Out("connected " + Host + ":" + Port);
                SendHello();
                reader = new Thread(ReadLoop) { IsBackground = true };
                reader.Start();
                CaptureLoop();
            }
            catch (Exception error)
            {
                Out("link-error " + error.Message);
            }
            finally
            {
                try { if (Stream != null) Stream.Close(); } catch { }
                try { if (Client != null) Client.Close(); } catch { }
                Client = null; Stream = null;
            }
            if (!Stop) Thread.Sleep(1000);
        }
        return 0;
    }

    static void Out(string line)
    {
        try { Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + line); Console.Out.Flush(); } catch { }
    }

    // ------------------------------------------------------------- monitors
    static bool FindMonitor()
    {
        int best = -1;
        List<IntPtr> found = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate (IntPtr h, IntPtr dc, ref RECT r, IntPtr data)
        {
            found.Add(h);
            return true;
        }, IntPtr.Zero);
        IntPtr chosen = IntPtr.Zero;
        MONITORINFOEX chosenInfo = new MONITORINFOEX();
        foreach (IntPtr h in found)
        {
            MONITORINFOEX info = new MONITORINFOEX();
            info.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
            if (!GetMonitorInfo(h, ref info)) continue;
            bool primary = (info.dwFlags & 1) != 0;
            if (primary) continue; // the second desktop is never the user's own screen
            int width = info.rcMonitor.Right - info.rcMonitor.Left;
            int height = info.rcMonitor.Bottom - info.rcMonitor.Top;
            if (!string.IsNullOrEmpty(MonDevice) && MonDevice != "2")
            {
                if (string.Equals(info.szDevice, MonDevice, StringComparison.OrdinalIgnoreCase)) { chosen = h; chosenInfo = info; break; }
            }
            if (width * height > best) { best = width * height; chosen = h; chosenInfo = info; }
        }
        if (chosen == IntPtr.Zero) return false;
        MonHandle = chosen;
        MonX = chosenInfo.rcMonitor.Left;
        MonY = chosenInfo.rcMonitor.Top;
        MonW = Math.Max(1, chosenInfo.rcMonitor.Right - chosenInfo.rcMonitor.Left);
        MonH = Math.Max(1, chosenInfo.rcMonitor.Bottom - chosenInfo.rcMonitor.Top);
        MonDevice = chosenInfo.szDevice;
        double ratio = (double)MonH / MonW;
        OutH = Math.Max(2, (int)Math.Round(OutW * ratio));
        return true;
    }

    // -------------------------------------------------------------- framing
    static void SendHello()
    {
        byte[] b = new byte[32];
        Encoding.ASCII.GetBytes("VDHL").CopyTo(b, 0);
        WriteInt(b, 4, MonW); WriteInt(b, 8, MonH);
        WriteInt(b, 12, MonX); WriteInt(b, 16, MonY);
        WriteInt(b, 20, MonW); WriteInt(b, 24, MonH);
        WriteInt(b, 28, Quality);
        Send(b);
        Out("hello " + MonW + "x" + MonH + " at " + MonX + "," + MonY + " -> " + OutW + "x" + OutH + " [" + MonDevice + "]");
    }

    static void WriteInt(byte[] b, int at, int value)
    {
        b[at] = (byte)(value & 0xFF);
        b[at + 1] = (byte)((value >> 8) & 0xFF);
        b[at + 2] = (byte)((value >> 16) & 0xFF);
        b[at + 3] = (byte)((value >> 24) & 0xFF);
    }

    static void Send(byte[] data)
    {
        lock (WriteLock)
        {
            if (Stream == null) throw new IOException("no-stream");
            Stream.Write(data, 0, data.Length);
        }
    }

    static ImageCodecInfo jpegCodec;
    static EncoderParameters jpegParams;

    static void CaptureLoop()
    {
        if (jpegCodec == null)
        {
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
                if (codec.MimeType == "image/jpeg") { jpegCodec = codec; break; }
            jpegParams = new EncoderParameters(1);
            jpegParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Quality);
        }

        using (Bitmap small = new Bitmap(OutW, OutH, PixelFormat.Format24bppRgb))
        using (Graphics smallG = Graphics.FromImage(small))
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            Stopwatch clock = Stopwatch.StartNew();
            long frameBudget = 1000L / Fps;
            while (!Stop)
            {
                long started = clock.ElapsedMilliseconds;
                try
                {
                    /* Stretch straight from the screen DC. GDI+ DrawImage applies
                       colour management that visibly darkens this desktop; GDI
                       StretchBlt with HALFTONE keeps the pixels the user sees. */
                    IntPtr target = smallG.GetHdc();
                    SetStretchBltMode(target, HALFTONE);
                    StretchBlt(target, 0, 0, OutW, OutH, screenDc, MonX, MonY, MonW, MonH, SRCCOPY);
                    smallG.ReleaseHdc(target);

                    using (MemoryStream buffer = new MemoryStream(160 * 1024))
                    {
                        small.Save(buffer, jpegCodec, jpegParams);
                        byte[] jpeg = buffer.ToArray();
                        SendFrame(jpeg);
                    }
                    SendCursor();
                }
                catch (Exception error)
                {
                    Out("capture-error " + error.Message);
                    try { if (Stream != null) Stream.Close(); } catch { }
                    return;
                }
                long spent = clock.ElapsedMilliseconds - started;
                long wait = frameBudget - spent;
                if (wait > 0) Thread.Sleep((int)wait);
            }
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    static void SendFrame(byte[] jpeg)
    {
        byte[] head = new byte[20];
        Encoding.ASCII.GetBytes("VDFR").CopyTo(head, 0);
        WriteInt(head, 4, ++Seq);
        WriteInt(head, 8, OutW);
        WriteInt(head, 12, OutH);
        WriteInt(head, 16, jpeg.Length);
        byte[] packet = new byte[20 + jpeg.Length];
        Buffer.BlockCopy(head, 0, packet, 0, 20);
        Buffer.BlockCopy(jpeg, 0, packet, 20, jpeg.Length);
        Send(packet);
    }

    static void SendCursor()
    {
        /* Report the agent's own pointer, not the session pointer: the human's
           arrow lives on their screen and must never be mirrored here as if it
           were the other mouse. */
        int visible = AiVisible ? 1 : 0;
        byte[] b = new byte[20];
        Encoding.ASCII.GetBytes("VDCU").CopyTo(b, 0);
        WriteInt(b, 4, visible == 1 ? AiX : -1);
        WriteInt(b, 8, visible == 1 ? AiY : -1);
        WriteInt(b, 12, visible);
        WriteInt(b, 16, AiDown ? 1 : 0);
        try { Send(b); } catch { }
    }

    static void MarkAi(double nx, double ny)
    {
        AiX = (int)Math.Round(Math.Max(0, Math.Min(1, nx)) * (MonW - 1));
        AiY = (int)Math.Round(Math.Max(0, Math.Min(1, ny)) * (MonH - 1));
        AiVisible = true;
    }

    /* Clicking something on the second screen can open a window on the primary
       one — Windows puts new windows on the display of the foreground window, and
       single-instance apps (Edge, Explorer) just raise the copy that already
       lives there. For a moment after a press, a window that jumps to the
       foreground on the primary display is moved over here instead. The window is
       short on purpose: an alt-tab by the user 0.7 s after their click would
       otherwise move their own program. */
    static void WatchWindowOnSecondScreen(IntPtr before, HashSet<IntPtr> existed)
    {
        Thread t = new Thread(() =>
        {
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(90);
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == before) continue;
                if (!IsWindowVisible(fg)) continue;
                /* Never drag the user's own already-open program over here. Only a
                   window that did not exist before the press, or a File Explorer
                   window (which re-uses its single instance when a folder is
                   opened), may be moved. Browsers and editors already open on the
                   user's screen stay exactly where they are. */
                if (existed != null && existed.Contains(fg))
                {
                    StringBuilder cls = new StringBuilder(128);
                    GetClassName(fg, cls, 128);
                    if (cls.ToString() != "CabinetWClass") continue;
                }
                RECT r;
                if (!GetWindowRect(fg, out r)) continue;
                int w = r.Right - r.Left, h = r.Bottom - r.Top;
                if (w < 220 || h < 140) continue;
                if (r.Left >= MonX && r.Left < MonX + MonW) return; // already here
                SetWindowPos(fg, IntPtr.Zero, MonX + 80, MonY + 60,
                    Math.Min(1200, MonW - 160), Math.Min(800, MonH - 120), 0x0040);
                LogClick("moved-window", "auto", r.Left, r.Top);
                return;
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    /* A posted click does not activate the window it opens: Explorer and Edge
       create it in the background, so the foreground watcher above never sees it
       and the new window lands on the user's own screen — the exact complaint
       "I opened it inside the second desktop and it showed up on my desktop".
       Snapshot the top-level windows before the click and move every NEW normal
       window over to the second screen for the next second. */
    static HashSet<IntPtr> SnapshotWindows()
    {
        HashSet<IntPtr> set = new HashSet<IntPtr>();
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            if (IsWindowVisible(h)) set.Add(h);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    static void WatchNewWindowsOnSecondScreen(HashSet<IntPtr> before)
    {
        Thread t = new Thread(() =>
        {
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(90);
                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (before.Contains(h)) return true;
                    if (!IsWindowVisible(h)) return true;
                    if (GetWindow(h, 4) != IntPtr.Zero) return true; // owned popup / tool window
                    RECT r;
                    if (!GetWindowRect(h, out r)) return true;
                    int w = r.Right - r.Left, hh = r.Bottom - r.Top;
                    if (w < 220 || hh < 140) return true;
                    if (r.Left >= MonX && r.Left < MonX + MonW) return true; // already over here
                    SetWindowPos(h, IntPtr.Zero, MonX + 80, MonY + 60,
                        Math.Min(1200, MonW - 160), Math.Min(800, MonH - 120), 0x0040);
                    LogClick("moved-new-window", "auto", r.Left, r.Top);
                    return true;
                }, IntPtr.Zero);
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    static bool IsAi(Dictionary<string, object> o)    {
        return o.ContainsKey("actor") && string.Equals(Convert.ToString(o["actor"]), "ai", StringComparison.OrdinalIgnoreCase);
    }

    /* Every injected press is recorded with the window that owns that pixel. When
       a click "does nothing", this says whether it arrived at all and what it hit,
       instead of guessing from the picture afterwards. */
    static void LogClick(string kind, string actor, int sx, int sy)
    {
        try
        {
            POINT p; p.X = sx; p.Y = sy;
            IntPtr h = WindowFromPoint(p);
            StringBuilder sb = new StringBuilder(256);
            if (h != IntPtr.Zero) GetWindowText(h, sb, 256);
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + kind + " actor=" + actor +
                " screen=" + sx + "," + sy + " local=" + (sx - MonX) + "," + (sy - MonY) +
                " hwnd=" + h + " title=" + sb.ToString();
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dsh-vd-input.log"), line + "\r\n");
        }
        catch { }
    }

    // --------------------------------------------------------------- reader
    static void ReadLoop()
    {
        byte[] head = new byte[8];
        try
        {
            while (!Stop)
            {
                if (!ReadExactly(head, 8)) break;
                string magic = Encoding.ASCII.GetString(head, 0, 4);
                int len = BitConverter.ToInt32(head, 4);
                if (magic != "VDCT" || len <= 0 || len > 8 * 1024 * 1024) break;
                byte[] body = new byte[len];
                if (!ReadExactly(body, len)) break;
                string json = Encoding.UTF8.GetString(body);
                try { Handle(json); }
                catch (Exception error)
                {
                    Out("cmd-error " + error.Message);
                }
            }
        }
        catch (Exception error)
        {
            Out("reader-ended " + error.Message);
        }
        finally
        {
            try { if (Stream != null) Stream.Close(); } catch { }
        }
    }

    static bool ReadExactly(byte[] buffer, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = Stream.Read(buffer, got, count - got);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    /* Keyboard has no coordinates: SendInput types into whatever window holds the
       session's one focus. If that window lives on the user's own screen, the text
       would land in their browser instead of the second display. So a key command
       is only executed when the foreground window belongs to the extended display
       (or can be moved there by activating the window under the last click). */
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const uint GA_ROOT = 2;

    static bool WindowOnMonitor(IntPtr h)
    {
        return h != IntPtr.Zero && MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST) == MonHandle;
    }

    static bool FocusOnMonitor()
    {
        if (WindowOnMonitor(GetForegroundWindow())) return true;
        if (!LastValid) return false;
        POINT p;
        p.X = LastX; p.Y = LastY;
        IntPtr target = GetAncestor(WindowFromPoint(p), GA_ROOT);
        if (!WindowOnMonitor(target)) return false;
        SetForegroundWindow(target);
        Thread.Sleep(40);
        return WindowOnMonitor(GetForegroundWindow());
    }

    static void RequireMonitorFocus()
    {
        if (!FocusOnMonitor()) throw new Exception("monitor-not-focused");
    }

    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern IntPtr ChildWindowFromPointEx(IntPtr h, POINT p, uint flags);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    public delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);

    static bool postDown;
    /* The window the last POSTED click went to. Keys follow it: posted messages
       never change the session's focus, so "type into the last window I clicked
       on desktop 2" is the only way to type there without stealing focus from
       whatever the user has open on their own screen. */
    static IntPtr lastPostHwnd = IntPtr.Zero;

    static void PostVk(IntPtr h, int vk, bool down)
    {
        PostMessage(h, down ? 0x0100 : 0x0101, (IntPtr)vk,
            (IntPtr)(down ? 1 : unchecked((int)0xC0000001)));
    }

    static void PostChars(IntPtr h, string text)
    {
        foreach (char ch in text) PostMessage(h, 0x0102, (IntPtr)ch, (IntPtr)1);
    }

    static void LogPost(string action, int sx, int sy, IntPtr h, POINT c)
    {
        try
        {
            var sb = new System.Text.StringBuilder(128);
            GetClassName(h, sb, 128);
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dsh-vd-post.log"),
                DateTime.Now.ToString("HH:mm:ss.fff") + " " + action + " screen=" + sx + "," + sy + " client=" + c.X + "," + c.Y + " hwnd=" + h + " class=" + sb + Environment.NewLine);
        }
        catch { }
    }

    /* Post a mouse message straight to the window under the point. Nothing here
       moves the physical pointer, so the user's arrow stays on their own screen
       the whole time — the two cursors stay independent. */
    static void PostAt(int sx, int sy, string action, int delta)
    {
        POINT p;
        p.X = sx; p.Y = sy;
        IntPtr h = WindowFromPoint(p);
        if (h == IntPtr.Zero) return;
        IntPtr child = ChildWindowFromPointEx(h, p, 0x0007); // skip invisible/disabled/transparent
        while (child != IntPtr.Zero && child != h)
        {
            h = child;
            child = ChildWindowFromPointEx(h, p, 0x0007);
        }
        POINT c = p;
        ScreenToClient(h, ref c);
        int lp = ((c.Y & 0xFFFF) << 16) | (c.X & 0xFFFF);
        switch (action)
        {
            case "click":
                PostMessage(h, 0x0201, (IntPtr)1, (IntPtr)lp);
                Thread.Sleep(12);
                PostMessage(h, 0x0202, IntPtr.Zero, (IntPtr)lp);
                break;
            case "rclick":
                PostMessage(h, 0x0204, (IntPtr)2, (IntPtr)lp);
                Thread.Sleep(12);
                PostMessage(h, 0x0205, IntPtr.Zero, (IntPtr)lp);
                break;
            case "dblclick":
                for (int i = 0; i < 2; i++)
                {
                    PostMessage(h, 0x0201, (IntPtr)1, (IntPtr)lp);
                    Thread.Sleep(8);
                    PostMessage(h, 0x0202, IntPtr.Zero, (IntPtr)lp);
                    Thread.Sleep(8);
                }
                break;
            case "down":
                postDown = true;
                PostMessage(h, 0x0201, (IntPtr)1, (IntPtr)lp);
                break;
            case "up":
                postDown = false;
                PostMessage(h, 0x0202, IntPtr.Zero, (IntPtr)lp);
                break;
            case "move":
                PostMessage(h, 0x0200, (IntPtr)(postDown ? 1 : 0), (IntPtr)lp);
                break;
            case "wheel":
                /* WM_MOUSEWHEEL takes SCREEN coordinates in lParam and the signed
                   delta in the high word of wParam — the client-space lp above is
                   wrong for this one, so build it here. */
                PostMessage(h, 0x020A, (IntPtr)((delta & 0xFFFF) << 16),
                    (IntPtr)(((sy & 0xFFFF) << 16) | (sx & 0xFFFF)));
                break;
        }
        LogPost(action, sx, sy, h, c);
        lastPostHwnd = h;
    }

    // --------------------------------------------------------------- commands
    static void Handle(string json)
    {
        Dictionary<string, object> o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        int id = o.ContainsKey("id") ? Convert.ToInt32(o["id"]) : 0;
        string cmd = o.ContainsKey("cmd") ? Convert.ToString(o["cmd"]) : "";
        bool ok = true;
        string error = "";
        try
        {
            switch (cmd)
            {
                case "ping": break;
                case "post":
                {
                    /* Deliver a click without touching the system pointer. The
                       panel is a picture of the second screen; moving the one
                       hardware pointer there and back is what made the user's
                       arrow flicker, vanish on right click and get "stuck" after
                       a long press. A posted message lands on the window under
                       the point with coordinates of our choosing, and the arrow
                       under the user's hand never moves. */
                    string act = o.ContainsKey("action") ? Convert.ToString(o["action"]) : "click";
                    int delta = o.ContainsKey("delta") ? Convert.ToInt32(Num(o, "delta")) : 0;
                    /* The posted click opens windows wherever Windows decides —
                       no automatic moving. Relocating a window after the click
                       also dragged the user's own programs across screens, which
                       is worse than an app appearing on the wrong display. */
                    PostAt(Px(Num(o, "x")), Py(Num(o, "y")), act, delta);
                    break;
                }
                case "postdrag":
                {
                    /* A drag made of posted messages: press, a few moves, release.
                       The window under the press keeps receiving the moves even
                       when the pointer travels over another window, because the
                       coordinates are ours, not the hardware cursor's. */
                    int x1 = Px(Num(o, "x1")), y1 = Py(Num(o, "y1"));
                    int x2 = Px(Num(o, "x2")), y2 = Py(Num(o, "y2"));
                    PostAt(x1, y1, "down", 0);
                    for (int i = 1; i <= 8; i++)
                    {
                        Thread.Sleep(18);
                        PostAt(x1 + (x2 - x1) * i / 8, y1 + (y2 - y1) * i / 8, "move", 0);
                    }
                    Thread.Sleep(18);
                    PostAt(x2, y2, "up", 0);
                    break;
                }
                case "move":
                    if (IsAi(o) && o.ContainsKey("x")) MarkAi(Num(o, "x"), Num(o, "y"));
                    MoveTo(Num(o, "x"), Num(o, "y"));
                    break;
                case "click":
                {
                    bool restore = o.ContainsKey("restore") && Convert.ToBoolean(o["restore"]);
                    bool ai = IsAi(o);
                    IntPtr beforeFg = GetForegroundWindow();
                    if (restore) SaveCursorHome();
                    /* A tap has to finish before the user can notice the pointer
                       left their screen: put it down, press, release and put it
                       back in a couple of frames. Longer sleeps here were the
                       "my arrow jumped to the other desktop" complaint. */
                    if (o.ContainsKey("x"))
                    {
                        if (ai) MarkAi(Num(o, "x"), Num(o, "y"));
                        MoveTo(Num(o, "x"), Num(o, "y"));
                        Thread.Sleep(2);
                        LogClick("click", ai ? "ai" : "human", Px(Num(o, "x")), Py(Num(o, "y")));
                    }
                    string button = o.ContainsKey("button") ? Convert.ToString(o["button"]) : "left";
                    int times = o.ContainsKey("clicks") ? Convert.ToInt32(o["clicks"]) : 1;
                    times = Math.Max(1, Math.Min(3, times));
                    for (int i = 0; i < times; i++)
                    {
                        if (ai) AiDown = true;
                        Button(button, true); Thread.Sleep(9);
                        if (ai) AiDown = false;
                        Button(button, false); Thread.Sleep(9);
                    }
                    if (restore) RestoreCursorHome();
                    if (o.ContainsKey("x")) { /* window moving disabled: see post case */ }
                    break;
                }
                case "down":
                    if (o.ContainsKey("x"))
                    {
                        if (IsAi(o)) MarkAi(Num(o, "x"), Num(o, "y"));
                        SaveCursorHome(); MoveTo(Num(o, "x"), Num(o, "y")); Thread.Sleep(6);
                    }
                    if (IsAi(o)) AiDown = true;
                    Button(o.ContainsKey("button") ? Convert.ToString(o["button"]) : "left", true);
                    break;
                case "up":
                    AiDown = false;
                    Button(o.ContainsKey("button") ? Convert.ToString(o["button"]) : "left", false);
                    if (o.ContainsKey("restore") && Convert.ToBoolean(o["restore"])) RestoreCursorHome();
                    break;
                case "drag":
                {
                    int x1 = Px(Num(o, "x1")), y1 = Py(Num(o, "y1"));
                    int x2 = Px(Num(o, "x2")), y2 = Py(Num(o, "y2"));
                    MoveAbs(x1, y1); Thread.Sleep(15);
                    Button("left", true);
                    int steps = o.ContainsKey("steps") ? Math.Max(2, Math.Min(40, Convert.ToInt32(o["steps"]))) : 14;
                    for (int s = 1; s <= steps; s++)
                    {
                        MoveAbs(x1 + (x2 - x1) * s / steps, y1 + (y2 - y1) * s / steps);
                        Thread.Sleep(6);
                    }
                    Thread.Sleep(15);
                    Button("left", false);
                    break;
                }
                case "scroll":
                {
                    if (o.ContainsKey("x")) { MoveTo(Num(o, "x"), Num(o, "y")); Thread.Sleep(8); }
                    int delta = o.ContainsKey("delta") ? Convert.ToInt32(o["delta"]) : -120;
                    if (delta == 0) delta = -120;
                    Wheel(delta);
                    break;
                }
                case "key":
                {
                    List<int> codes = new List<int>();
                    if (o.ContainsKey("keys")) foreach (string name in KeyNames(o["keys"])) codes.AddRange(ResolveKey(name));
                    else if (o.ContainsKey("combo")) foreach (string part in Convert.ToString(o["combo"]).Split('+')) codes.AddRange(ResolveKey(part));
                    /* Typing at desktop 2 must not pull the session focus away from
                       the user's own window. A posted key goes to the window the
                       last posted click landed on; only when nothing has been
                       clicked yet do we fall back to focusing that display. */
                    if (lastPostHwnd != IntPtr.Zero)
                    {
                        foreach (int vk in codes) { PostVk(lastPostHwnd, vk, true); PostVk(lastPostHwnd, vk, false); }
                    }
                    else
                    {
                        RequireMonitorFocus();
                        Chord(codes);
                    }
                    break;
                }
                case "hold":
                {
                    bool down = !o.ContainsKey("down") || Convert.ToBoolean(o["down"]);
                    if (lastPostHwnd != IntPtr.Zero)
                    {
                        if (o.ContainsKey("keys")) foreach (string name in KeyNames(o["keys"])) foreach (int vk in ResolveKey(name)) PostVk(lastPostHwnd, vk, down);
                        break;
                    }
                    RequireMonitorFocus();
                    if (o.ContainsKey("keys")) foreach (string name in KeyNames(o["keys"])) Hold(ResolveKey(name), down);
                    break;
                }
                case "type":
                    if (lastPostHwnd != IntPtr.Zero && o.ContainsKey("text"))
                    {
                        PostChars(lastPostHwnd, Convert.ToString(o["text"]));
                        break;
                    }
                    RequireMonitorFocus();
                    if (o.ContainsKey("text")) TypeText(Convert.ToString(o["text"]));
                    break;
                case "uia":
                    Reply("VDUI", id, true, "{\"nodes\":[]}");
                    return;
                case "fg":
                {
                    IntPtr h = GetForegroundWindow();
                    StringBuilder sb = new StringBuilder(512);
                    GetWindowText(h, sb, sb.Capacity);
                    Reply("VDUI", id, true, "{\"fg\":" + Quote(sb.ToString()) + "}");
                    return;
                }
                case "run":
                    if (o.ContainsKey("path")) Process.Start(Convert.ToString(o["path"]));
                    break;
                case "quit": Stop = true; break;
                default: throw new Exception("unknown-cmd:" + cmd);
            }
        }
        catch (Exception error2)
        {
            ok = false;
            error = error2.Message;
            Out("cmd-fail " + cmd + " " + error);
        }
        Reply("VDOK", id, ok, error);
    }

    static string Quote(string s)
    {
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    static void Reply(string magic, int id, bool ok, string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text ?? "");
        byte[] packet = new byte[16 + body.Length];
        Encoding.ASCII.GetBytes(magic).CopyTo(packet, 0);
        WriteInt(packet, 4, id);
        WriteInt(packet, 8, ok ? 1 : 0);
        WriteInt(packet, 12, body.Length);
        Buffer.BlockCopy(body, 0, packet, 16, body.Length);
        try { Send(packet); } catch { }
    }

    static double Num(Dictionary<string, object> o, string key)
    {
        if (!o.ContainsKey(key) || o[key] == null) return 0;
        return Convert.ToDouble(o[key]);
    }

    /* JavaScriptSerializer turns JSON arrays into ArrayList, not object[].
       Casting to object[] threw "cannot convert ArrayList to Object[]" for every
       chord key; enumerate whatever IEnumerable actually arrived. */
    static List<string> KeyNames(object value)
    {
        List<string> names = new List<string>();
        if (value == null) return names;
        if (value is string) { names.Add((string)value); return names; }
        System.Collections.IEnumerable list = value as System.Collections.IEnumerable;
        if (list == null) { names.Add(Convert.ToString(value)); return names; }
        foreach (object item in list) names.Add(Convert.ToString(item));
        return names;
    }

    static int Px(double nx) { return MonX + (int)Math.Round(Math.Max(0, Math.Min(1, nx)) * (MonW - 1)); }
    static int Py(double ny) { return MonY + (int)Math.Round(Math.Max(0, Math.Min(1, ny)) * (MonH - 1)); }

    static void MoveTo(double nx, double ny) { MoveAbs(Px(nx), Py(ny)); }

    /* The user's own pointer must not appear to live on the second display. A
       click still needs the system cursor there (there is one cursor per
       session), so its position is remembered and put back as soon as the click
       is delivered: the teleport is invisible at human timescales and the arrow
       is back under the user's hand afterwards. */
    static POINT homePos;
    static bool homeSaved;

    static void SaveCursorHome()
    {
        if (homeSaved) return;
        POINT p;
        if (!GetCursorPos(out p)) return;
        /* Never book the second display as "home". A second press that arrives
           while the pointer is already over there would record that spot and
           put the user's arrow back inside the picture every time, which is
           exactly the "my mouse is stuck in that screen" report. */
        if (p.X >= MonX && p.X < MonX + MonW && p.Y >= MonY && p.Y < MonY + MonH)
        {
            homePos = new POINT { X = GetSystemMetrics(0) / 2, Y = GetSystemMetrics(1) / 2 };
            homeSaved = true;
            return;
        }
        homePos = p;
        homeSaved = true;
    }

    static void RestoreCursorHome()
    {
        if (!homeSaved) return;
        SetCursorPos(homePos.X, homePos.Y);
        homeSaved = false;
    }

    static void MoveAbs(int x, int y)
    {
        LastX = x; LastY = y; LastValid = true;
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        INPUT input = new INPUT();
        input.type = 0;
        input.mi.dx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        input.mi.dy = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        input.mi.dwFlags = MOVE | ABSOLUTE | VIRTUALDESK;
        SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT)));
    }

    static void Button(string button, bool down)
    {
        uint flag = LEFTDOWN;
        if (button == "right") flag = down ? RIGHTDOWN : RIGHTUP;
        else if (button == "middle") flag = down ? MIDDLEDOWN : MIDDLEUP;
        else flag = down ? LEFTDOWN : LEFTUP;
        INPUT input = new INPUT();
        input.type = 0;
        input.mi.dwFlags = flag;
        SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT)));
    }

    static void Wheel(int delta)
    {
        INPUT input = new INPUT();
        input.type = 0;
        input.mi.dwFlags = WHEEL;
        input.mi.mouseData = unchecked((uint)delta);
        SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT)));
    }

    static void Key(ushort vk, bool up)
    {
        INPUT input = new INPUT();
        input.type = 1;
        input.ki.wVk = vk;
        input.ki.dwFlags = up ? KEYUP : 0;
        SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT)));
    }

    static void UnicodeChar(char c)
    {
        INPUT down = new INPUT();
        down.type = 1; down.ki.wScan = c; down.ki.dwFlags = UNICODE;
        INPUT up = down; up.ki.dwFlags = UNICODE | KEYUP;
        SendInput(2, new INPUT[] { down, up }, Marshal.SizeOf(typeof(INPUT)));
    }

    static List<int> ResolveKey(string name)
    {
        List<int> codes = new List<int>();
        if (string.IsNullOrEmpty(name)) return codes;
        name = name.Trim();
        if (name.Length == 1)
        {
            char c = char.ToUpperInvariant(name[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
            {
                codes.Add((int)c);
                return codes;
            }
        }
        if (Vk.ContainsKey(name)) { codes.Add(Vk[name]); return codes; }
        throw new Exception("unsupported-key:" + name);
    }

    static void Chord(List<int> codes)
    {
        foreach (int code in codes) { Key((ushort)code, false); Thread.Sleep(8); }
        for (int i = codes.Count - 1; i >= 0; i--) { Key((ushort)codes[i], true); Thread.Sleep(8); }
    }

    static void Hold(List<int> codes, bool down)
    {
        foreach (int code in codes) Key((ushort)code, !down);
    }

    static void TypeText(string text)
    {
        /* A burst of Unicode events faster than the target's message loop can eat
           them loses characters (Notepad swallowed "screen 12" in one go). 8 ms
           between characters is still far faster than a human and survives TSF. */
        foreach (char c in text)
        {
            UnicodeChar(c);
            Thread.Sleep(8);
        }
    }
}
