using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace MaaKes.Launcher;

/// <summary>
/// 启动器运行时的置顶半透明日志浮窗。使用 Win32 原生控件实现，不引入 WinForms 运行时依赖。
/// 窗口点击穿透、不抢焦点，日志按到达顺序实时显示。
/// </summary>
internal static class LogWindow
{
    private sealed class Native
    {
        internal const uint WM_DESTROY = 0x0002;
        internal const uint WM_TIMER = 0x0113;
        internal const uint WM_CTLCOLORSTATIC = 0x0138;
        internal const uint WM_SETFONT = 0x0030;
        internal const uint WM_GETTEXTLENGTH = 0x000E;
        internal const uint EM_SETSEL = 0x00B1;
        internal const uint EM_REPLACESEL = 0x00C2;
        internal const uint EM_SCROLLCARET = 0x00B7;
        internal const uint WS_POPUP = 0x80000000;
        internal const uint WS_BORDER = 0x00800000;
        internal const uint WS_CHILD = 0x40000000;
        internal const uint WS_VISIBLE = 0x10000000;
        internal const uint WS_VSCROLL = 0x00200000;
        internal const uint WS_EX_TOPMOST = 0x00000008;
        internal const uint WS_EX_TRANSPARENT = 0x00000020;
        internal const uint WS_EX_TOOLWINDOW = 0x00000080;
        internal const uint WS_EX_LAYERED = 0x00080000;
        internal const uint WS_EX_NOACTIVATE = 0x08000000;
        internal const uint ES_MULTILINE = 0x0004;
        internal const uint ES_AUTOVSCROLL = 0x0040;
        internal const uint ES_AUTOHSCROLL = 0x0080;
        internal const uint ES_READONLY = 0x0800;
        internal const uint LWA_ALPHA = 0x00000002;
        internal const int SW_SHOWNOACTIVATE = 4;
        internal const int SM_CXSCREEN = 0;
        internal const int TRANSPARENT = 1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public IntPtr Hwnd;
            public uint Message;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public POINT Pt;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct WNDCLASSEX
        {
            public uint CbSize;
            public uint Style;
            public IntPtr LpfnWndProc;
            public int CbClsExtra;
            public int CbWndExtra;
            public IntPtr HInstance;
            public IntPtr HIcon;
            public IntPtr HCursor;
            public IntPtr HbrBackground;
            public IntPtr LpszMenuName;
            public string LpszClassName;
            public IntPtr HIconSm;
        }

        internal delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName,
            uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
            IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        internal static extern bool UpdateWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        internal static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
        internal static extern IntPtr SendMessageText(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll")]
        internal static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int nIndex);

        [DllImport("gdi32.dll")]
        internal static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        internal static extern int SetBkColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        internal static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        internal static extern IntPtr CreateSolidBrush(int color);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr CreateFontW(int nHeight, int nWidth, int nEscapement, int nOrientation,
            int fnWeight, uint fdwItalic, uint fdwUnderline, uint fdwStrikeOut, uint fdwCharSet,
            uint fdwOutputPrecision, uint fdwClipPrecision, uint fdwQuality, uint fdwPitchAndFamily,
            string lpszFace);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll")]
        internal static extern uint GetDpiForSystem();
    }

    private static readonly ConcurrentQueue<string> PendingLines = new();
    private static IntPtr _edit;
    private static IntPtr _brush;
    private static Native.WndProcDelegate? _wndProcDelegate;

    private const string ClassName = "MaaKesLauncherLogWindow";
    private const int WindowWidth = 640;
    private const int WindowHeight = 380;
    private const int BackgroundColor = 0x00221E1C; // COLORREF: R=28 G=30 B=34
    private const int TextColor = 0x00E8E8E8;

    internal static void Append(string line)
    {
        PendingLines.Enqueue(line);
    }

    internal static void Start()
    {
        Thread thread = new(RunWindowThread)
        {
            IsBackground = true,
            Name = "MaaKesLogWindow"
        };
        thread.Start();
    }

    private static void RunWindowThread()
    {
        try
        {
            IntPtr hInstance = Native.GetModuleHandleW(null);
            _brush = Native.CreateSolidBrush(BackgroundColor);
            int dpi = (int)Native.GetDpiForSystem();
            if (dpi < 96)
                dpi = 96;
            int Scale(int value) => value * dpi / 96;
            IntPtr font = Native.CreateFontW(-Scale(15), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei UI");
            _wndProcDelegate = WndProc;

            Native.WNDCLASSEX wc = new()
            {
                CbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEX>(),
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                HInstance = hInstance,
                HbrBackground = _brush,
                LpszClassName = ClassName
            };
            Native.RegisterClassExW(ref wc);

            int width = Scale(WindowWidth);
            int height = Scale(WindowHeight);
            int x = Math.Max(0, Native.GetSystemMetrics(Native.SM_CXSCREEN) - width - Scale(24));
            IntPtr hwnd = Native.CreateWindowExW(
                Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE,
                ClassName, "Maa_KES 启动器日志", Native.WS_POPUP | Native.WS_BORDER,
                x, Scale(24), width, height, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                return;

            Native.SetLayeredWindowAttributes(hwnd, 0, 235, Native.LWA_ALPHA);

            IntPtr header = Native.CreateWindowExW(0, "STATIC", "Maa_KES 启动器日志", Native.WS_CHILD | Native.WS_VISIBLE,
                Scale(12), Scale(6), width - Scale(24), Scale(22), hwnd, (IntPtr)100, hInstance, IntPtr.Zero);
            _edit = Native.CreateWindowExW(0, "EDIT", "",
                Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_VSCROLL | Native.ES_MULTILINE | Native.ES_READONLY | Native.ES_AUTOVSCROLL,
                Scale(10), Scale(30), width - Scale(20), height - Scale(40), hwnd, (IntPtr)101, hInstance, IntPtr.Zero);

            if (header != IntPtr.Zero)
                Native.SendMessageW(header, Native.WM_SETFONT, font, (IntPtr)1);
            if (_edit != IntPtr.Zero)
                Native.SendMessageW(_edit, Native.WM_SETFONT, font, (IntPtr)1);

            Native.SetTimer(hwnd, (UIntPtr)1, 100, IntPtr.Zero);
            Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
            Native.UpdateWindow(hwnd);

            while (Native.GetMessageW(out Native.MSG msg, IntPtr.Zero, 0, 0))
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
        }
        catch
        {
        }
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_TIMER:
                Drain();
                return IntPtr.Zero;
            case Native.WM_CTLCOLORSTATIC:
                Native.SetTextColor(wParam, TextColor);
                Native.SetBkColor(wParam, BackgroundColor);
                Native.SetBkMode(wParam, Native.TRANSPARENT);
                return _brush;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private static void Drain()
    {
        if (_edit == IntPtr.Zero)
            return;

        StringBuilder builder = new();
        while (PendingLines.TryDequeue(out string? line))
            builder.Append(line).Append("\r\n");
        if (builder.Length == 0)
            return;

        int length = (int)Native.SendMessageW(_edit, Native.WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
        Native.SendMessageW(_edit, Native.EM_SETSEL, (IntPtr)length, (IntPtr)length);
        Native.SendMessageText(_edit, Native.EM_REPLACESEL, IntPtr.Zero, builder.ToString());
        Native.SendMessageW(_edit, Native.EM_SCROLLCARET, IntPtr.Zero, IntPtr.Zero);
    }
}
