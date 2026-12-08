using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace ConectaTI.App.Services;

/// <summary>
/// Ícone leve na Bandeja do Sistema (System Tray) via Win32 Shell_NotifyIconW puro,
/// sem dependência externa ou WinForms, com menu WPF contextual (Abrir, Favoritos, Recentes, Textos rápidos e Sair).
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint TrayCallbackMessage = 0x8000 + 0x201; // WM_APP + 0x201
    private const uint TrayIconId = 1;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private readonly Window _ownerWindow;
    private readonly Func<ContextMenu> _contextMenuFactory;
    private readonly Action _onRestoreRequested;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _iconAdded;
    private bool _ownsIcon;
    private bool _disposed;

    public bool IsVisible => _iconAdded;

    public SystemTrayService(
        Window ownerWindow,
        Action onRestoreRequested,
        Func<ContextMenu> contextMenuFactory)
    {
        _ownerWindow = ownerWindow;
        _onRestoreRequested = onRestoreRequested;
        _contextMenuFactory = contextMenuFactory;
    }

    public bool Show()
    {
        if (_disposed || !OperatingSystem.IsWindows())
            return false;

        if (_iconAdded)
            return true;

        var helper = new WindowInteropHelper(_ownerWindow);
        if (helper.Handle == IntPtr.Zero)
            helper.EnsureHandle();

        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero)
            return false;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        _hIcon = LoadApplicationIcon(out _ownsIcon);
        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _hIcon,
            szTip = "ConectaTI"
        };

        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
        return _iconAdded;
    }

    public void Hide()
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero)
            return;

        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId
        };
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _iconAdded = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)TrayCallbackMessage)
        {
            var mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                handled = true;
                _ownerWindow.Dispatcher.BeginInvoke(_onRestoreRequested);
            }
            else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                _ownerWindow.Dispatcher.BeginInvoke(ShowContextMenuAtCursor);
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenuAtCursor()
    {
        if (_disposed)
            return;

        var menu = _contextMenuFactory();
        menu.Placement = PlacementMode.MousePoint;
        if (_hwnd != IntPtr.Zero)
            SetForegroundWindow(_hwnd);
        menu.IsOpen = true;
    }

    private static IntPtr LoadApplicationIcon(out bool ownsIcon)
    {
        ownsIcon = false;
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var shfi = new SHFILEINFO();
                var res = SHGetFileInfoW(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x000000100 | 0x000000001);
                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                {
                    ownsIcon = true;
                    return shfi.hIcon;
                }
            }
        }
        catch { }

        return LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Hide();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
            _ownsIcon = false;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
