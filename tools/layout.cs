// layout.cs — 桌面图标布局的「读取 / 应用」小工具（同一份代码，在哪个会话里跑就操作哪个会话的桌面）
//
//   layout.exe --capture  out.tsv     读当前会话桌面上每个图标的 名字 + 坐标
//   layout.exe --apply    in.tsv      按名字把图标摆到记录的位置（自动关掉“自动排列”）
//
// 用途：让 DSH 虚拟桌面（真子会话）的图标摆放和主桌面一模一样。
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

static class L
{
    const uint LVM_FIRST = 0x1000;
    const uint LVM_GETITEMCOUNT = LVM_FIRST + 4;
    const uint LVM_SETITEMPOSITION = LVM_FIRST + 15;
    const uint LVM_GETITEMPOSITION = LVM_FIRST + 16;
    const uint LVM_GETITEMTEXTW = LVM_FIRST + 115;
    const uint LVM_REDRAWITEMS = LVM_FIRST + 21;
    const uint LVIF_TEXT = 0x0001;
    const int GWL_STYLE = -16;
    const int LVS_AUTOARRANGE = 0x0100;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string win);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string win);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int idx, int val);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAllocEx(IntPtr hp, IntPtr addr, IntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(IntPtr hp, IntPtr addr, IntPtr size, uint type);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr hp, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr hp, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    const uint PROCESS_VM_OPERATION = 0x0008, PROCESS_VM_READ = 0x0010, PROCESS_VM_WRITE = 0x0020, PROCESS_QUERY_INFORMATION = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    struct LVITEM
    {
        public uint mask;
        public int iItem;
        public int iSubItem;
        public uint state;
        public uint stateMask;
        public IntPtr pszText;
        public int cchTextMax;
        public int iImage;
        public IntPtr lParam;
        public int iIndent;
        public int iGroupId;
        public uint cColumns;
        public IntPtr puColumns;
        public IntPtr piColFmt;
        public int iGroup;
    }

    static IntPtr FindDesktopListView()
    {
        IntPtr progman = FindWindow("Progman", null);
        IntPtr defView = IntPtr.Zero;
        if (progman != IntPtr.Zero) defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView == IntPtr.Zero)
        {
            // 壁纸被 WorkerW 接管时的兜底：枚举所有 WorkerW
            IntPtr w = IntPtr.Zero;
            while (true)
            {
                w = FindWindowEx(IntPtr.Zero, w, "WorkerW", null);
                if (w == IntPtr.Zero) break;
                var dv = FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (dv != IntPtr.Zero) { defView = dv; break; }
            }
        }
        if (defView == IntPtr.Zero) return IntPtr.Zero;
        return FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
    }

    static int Main(string[] args)
    {
        if (args.Length < 2) { Console.WriteLine("usage: layout.exe --capture|--apply <file.tsv>"); return 2; }
        IntPtr lv = FindDesktopListView();
        if (lv == IntPtr.Zero) { Console.WriteLine("desktop listview not found"); return 3; }

        uint pid; GetWindowThreadProcessId(lv, out pid);
        IntPtr hp = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, false, pid);
        if (hp == IntPtr.Zero) { Console.WriteLine("openprocess failed " + Marshal.GetLastWin32Error()); return 4; }

        IntPtr remote = VirtualAllocEx(hp, IntPtr.Zero, (IntPtr)4096, 0x1000 /*COMMIT*/, 0x04 /*PAGE_READWRITE*/);
        if (remote == IntPtr.Zero) { Console.WriteLine("alloc failed"); CloseHandle(hp); return 5; }

        try
        {
            int count = (int)SendMessage(lv, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero);
            if (args[0] == "--capture") return Capture(lv, hp, remote, count, args[1]);
            if (args[0] == "--apply") return Apply(lv, hp, remote, count, args[1]);
        }
        finally
        {
            VirtualFreeEx(hp, remote, IntPtr.Zero, 0x8000);
            CloseHandle(hp);
        }
        Console.WriteLine("unknown mode");
        return 2;
    }

    static string ItemText(IntPtr lv, IntPtr hp, IntPtr remote, int i)
    {
        var it = new LVITEM();
        it.mask = LVIF_TEXT;
        it.iItem = i;
        it.iSubItem = 0;
        it.pszText = (IntPtr)((long)remote + 512);
        it.cchTextMax = 260;

        int size = Marshal.SizeOf(typeof(LVITEM));
        byte[] buf = new byte[size];
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.StructureToPtr(it, p, false);
        Marshal.Copy(p, buf, 0, size);
        Marshal.FreeHGlobal(p);

        IntPtr written;
        WriteProcessMemory(hp, remote, buf, (IntPtr)size, out written);
        SendMessage(lv, LVM_GETITEMTEXTW, (IntPtr)i, remote);

        byte[] text = new byte[520];
        IntPtr read;
        ReadProcessMemory(hp, (IntPtr)((long)remote + 512), text, (IntPtr)text.Length, out read);
        string s = Encoding.Unicode.GetString(text);
        int z = s.IndexOf('\0');
        return z >= 0 ? s.Substring(0, z) : s;
    }

    static void ItemPos(IntPtr lv, IntPtr hp, IntPtr remote, int i, out int x, out int y)
    {
        SendMessage(lv, LVM_GETITEMPOSITION, (IntPtr)i, remote);
        byte[] b = new byte[8];
        IntPtr read;
        ReadProcessMemory(hp, remote, b, (IntPtr)8, out read);
        x = BitConverter.ToInt32(b, 0);
        y = BitConverter.ToInt32(b, 4);
    }

    static int Capture(IntPtr lv, IntPtr hp, IntPtr remote, int count, string path)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            string name = ItemText(lv, hp, remote, i);
            int x, y; ItemPos(lv, hp, remote, i, out x, out y);
            sb.Append(name.Replace('\t', ' ')).Append('\t').Append(x).Append('\t').Append(y).Append('\n');
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine("captured " + count);
        return 0;
    }

    static int Apply(IntPtr lv, IntPtr hp, IntPtr remote, int count, string path)
    {
        if (!File.Exists(path)) { Console.WriteLine("no file"); return 6; }

        // 关掉「自动排列」，否则摆上去会被弹回网格
        int style = GetWindowLong(lv, GWL_STYLE);
        if ((style & LVS_AUTOARRANGE) != 0) SetWindowLong(lv, GWL_STYLE, style & ~LVS_AUTOARRANGE);

        var want = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
        {
            var f = line.Split('\t');
            if (f.Length < 3) continue;
            int x, y;
            if (!int.TryParse(f[1], out x) || !int.TryParse(f[2], out y)) continue;
            want[f[0]] = new[] { x, y };
        }

        int moved = 0, missed = 0;
        for (int i = 0; i < count; i++)
        {
            string name = ItemText(lv, hp, remote, i);
            int[] xy;
            if (!want.TryGetValue(name, out xy)) { missed++; continue; }
            int packed = ((xy[1] & 0xFFFF) << 16) | (xy[0] & 0xFFFF);
            SendMessage(lv, LVM_SETITEMPOSITION, (IntPtr)i, (IntPtr)packed);
            moved++;
        }
        SendMessage(lv, LVM_REDRAWITEMS, (IntPtr)0, (IntPtr)(count - 1));
        Console.WriteLine("moved=" + moved + " unmatched=" + missed + " total=" + count);
        return 0;
    }
}
