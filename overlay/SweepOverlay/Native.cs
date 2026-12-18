using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SweepOverlay;

static class Native
{
    // ---- serial
    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3;
    public const uint SETDTR = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct DCB
    {
        public uint DCBlength, BaudRate, Flags;
        public ushort wReserved, XonLim, XoffLim;
        public byte ByteSize, Parity, StopBits;
        public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
                    WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
                                                    uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool GetCommState(SafeFileHandle h, ref DCB dcb);
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool SetCommState(SafeFileHandle h, ref DCB dcb);
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool SetCommTimeouts(SafeFileHandle h, ref COMMTIMEOUTS t);
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool EscapeCommFunction(SafeFileHandle h, uint func);
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle h, byte[] buf, int count, out int read, IntPtr overlapped);
    [DllImport("kernel32", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle h, byte[] buf, int count, out int written, IntPtr overlapped);

    // ---- console (for --autostart and errors when started from a terminal)
    [DllImport("kernel32")]
    public static extern bool AttachConsole(int pid);
    [DllImport("kernel32")]
    public static extern bool FreeConsole();

    // ---- process lifetime
    [DllImport("kernel32")]
    public static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
    [DllImport("kernel32")]
    public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    public static extern int RegisterApplicationRestart(string? args, int flags);

    public const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessW(string? app, System.Text.StringBuilder cmdLine, IntPtr procAttr, IntPtr threadAttr,
        bool inherit, uint flags, IntPtr env, string? cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32")]
    public static extern bool CloseHandle(IntPtr h);

    // ---- window
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                     WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8;
    public const int GWL_EXSTYLE = -20;
    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    public const int SW_HIDE = 0;
    public const int WM_CLOSE = 0x10, WM_NCHITTEST = 0x84, WM_MOUSEACTIVATE = 0x21, WM_APP = 0x8000,
                     WM_DISPLAYCHANGE = 0x7E, WM_DPICHANGED = 0x2E0, WM_SETTINGCHANGE = 0x1A;
    public const int HTTRANSPARENT = -1, MA_NOACTIVATE = 3;
    public const int ULW_ALPHA = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE { public int W, H; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32", SetLastError = true)]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT dst, ref SIZE size,
                                                  IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
    [DllImport("user32")]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32")]
    public static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    [DllImport("user32")]
    public static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32")]
    public static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
    [DllImport("user32")]
    public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32")]
    public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("user32")]
    public static extern bool DestroyIcon(IntPtr h);

    [DllImport("gdi32")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32")]
    public static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32")]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("shcore")]
    public static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
}
