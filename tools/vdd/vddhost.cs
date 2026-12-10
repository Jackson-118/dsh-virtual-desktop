using System;
using System.Runtime.InteropServices;
using System.Threading;

// Minimal Parsec VDD controller: add a virtual display and keep it alive by pinging.
// Usage:
//   vddhost.exe run [count]      add <count> displays (default 1) and ping until killed
//   vddhost.exe add [count]      add displays, ping 2s, print indices, exit (display will drop)
//   vddhost.exe version          print driver minor version
public static class VddHost
{
    const uint DIGCF_PRESENT = 0x2;
    const uint DIGCF_DEVICEINTERFACE = 0x10;
    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1;
    const uint FILE_SHARE_WRITE = 2;
    const uint OPEN_EXISTING = 3;
    const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;

    const uint VDD_IOCTL_ADD = 0x0022e004;
    const uint VDD_IOCTL_REMOVE = 0x0022a008;
    const uint VDD_IOCTL_UPDATE = 0x0022a00c;
    const uint VDD_IOCTL_VERSION = 0x0022e010;

    static readonly Guid AdapterGuid = new Guid("00b41627-04c4-429e-a26e-0265cf50c8fa");

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    struct SP_DEVICE_INTERFACE_DETAIL_DATA_A
    {
        public int cbSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1024)]
        public string DevicePath;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, int DeviceInterfaceDetailDataSize, out int RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, int nInBufferSize, byte[] lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(IntPtr hFile, IntPtr lpOverlapped, out int lpNumberOfBytesTransferred, bool bWait);

    static IntPtr OpenDevice()
    {
        Guid g = AdapterGuid;
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1)) return IntPtr.Zero;
        try
        {
            SP_DEVICE_INTERFACE_DATA did = new SP_DEVICE_INTERFACE_DATA();
            did.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did); i++)
            {
                int required = 0;
                SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required <= 0) continue;
                IntPtr buf = Marshal.AllocHGlobal(required);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    int got = 0;
                    if (SetupDiGetDeviceInterfaceDetail(set, ref did, buf, required, out got, IntPtr.Zero))
                    {
                        string path = Marshal.PtrToStringAnsi(new IntPtr(buf.ToInt64() + 4));
                        IntPtr h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                            IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED | FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);
                        if (h != IntPtr.Zero && h != new IntPtr(-1)) return h;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return IntPtr.Zero;
    }

    static int IoControl(IntPtr h, uint code, byte[] data)
    {
        byte[] inBuf = new byte[32];
        if (data != null) Array.Copy(data, inBuf, Math.Min(data.Length, 32));
        byte[] outBuf = new byte[4];
        int transferred;
        IntPtr evt = CreateEvent(IntPtr.Zero, true, false, null);
        // Build a minimal OVERLAPPED struct with the event handle.
        IntPtr ov = Marshal.AllocHGlobal(IntPtr.Size == 8 ? 32 : 20);
        try
        {
            for (int i = 0; i < (IntPtr.Size == 8 ? 32 : 20); i++) Marshal.WriteByte(ov, i, 0);
            Marshal.WriteIntPtr(ov, IntPtr.Size == 8 ? 16 : 8, evt);
            bool ok = DeviceIoControl(h, code, inBuf, inBuf.Length, outBuf, 4, out transferred, ov);
            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 997) return -1;
            }
            int n;
            if (!GetOverlappedResult(h, ov, out n, true)) return -1;
        }
        finally { Marshal.FreeHGlobal(ov); CloseHandle(evt); }
        return BitConverter.ToInt32(outBuf, 0);
    }

    public static int Main(string[] args)
    {
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "run";
        int count = args.Length > 1 ? int.Parse(args[1]) : 1;
        IntPtr h = OpenDevice();
        if (h == IntPtr.Zero) { Console.Error.WriteLine("device-not-found"); return 2; }

        int ver = IoControl(h, VDD_IOCTL_VERSION, null);
        if (cmd == "version") { Console.WriteLine(ver); return 0; }

        for (int i = 0; i < count; i++)
        {
            int idx = IoControl(h, VDD_IOCTL_ADD, null);
            Console.WriteLine("added:" + idx);
            IoControl(h, VDD_IOCTL_UPDATE, null);
        }

        if (cmd == "add")
        {
            Thread.Sleep(1500);
            IoControl(h, VDD_IOCTL_UPDATE, null);
            CloseHandle(h);
            return 0;
        }

        Console.WriteLine("keepalive-start");
        DateTime last = DateTime.UtcNow;
        while (true)
        {
            Thread.Sleep(40);
            IoControl(h, VDD_IOCTL_UPDATE, null);
            if ((DateTime.UtcNow - last).TotalSeconds > 10) { Console.WriteLine("alive"); last = DateTime.UtcNow; }
        }
    }
}
