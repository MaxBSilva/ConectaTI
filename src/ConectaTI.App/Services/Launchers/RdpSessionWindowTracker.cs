using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ConectaTI.App.Models;

namespace ConectaTI.App.Services.Launchers;

public sealed record TrackedRdpSession(
    int ProcessId,
    string ConnectionName,
    EnvironmentType Environment,
    string Endpoint,
    DateTime StartedAtUtc);

/// <summary>
/// Acompanha sessões mstsc.exe iniciadas pelo ConectaTI por PID:
/// 1) Reforça o título da janela TscShellContainerClass (Barra de Tarefas / Alt+Tab / Modo Janela) caso o MSTSC sobrescreva o nome do arquivo .rdp.
/// 2) Quando habilitado, exibe uma etiqueta flutuante discreta click-through (sem roubar foco nem interceptar cliques)
///    no canto superior do monitor quando a sessão está em tela inteira, resolvendo a limitação nativa da Connection Bar do mstsc.exe.
/// </summary>
public sealed class RdpSessionWindowTracker : IDisposable
{
    public static RdpSessionWindowTracker Shared { get; } = new();

    private readonly ConcurrentDictionary<int, TrackedRdpSession> _sessions = new();
    private readonly object _sync = new();
    private Func<bool> _isOverlayEnabled = () => true;
    private Dispatcher? _uiDispatcher;
    private DispatcherTimer? _pollTimer;
    private RdpSessionBannerWindow? _bannerWindow;
    private int _currentBannerPid;
    private bool _disposed;

    public int TrackedSessionCount => _sessions.Count;

    public void Configure(Dispatcher uiDispatcher, Func<bool> isOverlayEnabled)
    {
        lock (_sync)
        {
            _uiDispatcher = uiDispatcher;
            _isOverlayEnabled = isOverlayEnabled ?? (() => true);
        }
    }

    public static string FormatWindowTitle(string connectionName, string endpoint)
    {
        var cleanName = string.IsNullOrWhiteSpace(connectionName) ? L.Text("Conexão RDP") : connectionName.Trim();
        var cleanEndpoint = (endpoint ?? string.Empty).Trim();
        return string.IsNullOrEmpty(cleanEndpoint)
            ? $"{cleanName} - {L.Text("Conexão de Área de Trabalho Remota")}"
            : $"{cleanName} - {cleanEndpoint} - {L.Text("Conexão de Área de Trabalho Remota")}";
    }

    public static string FormatEnvironmentTag(EnvironmentType environment) => environment switch
    {
        EnvironmentType.Production => "PROD",
        EnvironmentType.Staging => "HML",
        EnvironmentType.Testing => "TESTE",
        EnvironmentType.Other => "OUTRO",
        _ => string.Empty
    };

    public static string FormatOverlayBadgeText(string connectionName, EnvironmentType environment, string endpoint)
    {
        var cleanName = string.IsNullOrWhiteSpace(connectionName) ? L.Text("Conexão RDP") : connectionName.Trim();
        var cleanEndpoint = (endpoint ?? string.Empty).Trim();
        var envTag = FormatEnvironmentTag(environment);
        var prefix = string.IsNullOrEmpty(envTag) ? string.Empty : $"[{envTag}] ";
        return string.IsNullOrEmpty(cleanEndpoint)
            ? $"{prefix}{cleanName}"
            : $"{prefix}{cleanName} • {cleanEndpoint}";
    }

    public void TrackLaunchedSession(int processId, string connectionName, EnvironmentType environment, string endpoint)
    {
        if (_disposed || processId <= 0)
            return;

        var session = new TrackedRdpSession(
            processId,
            string.IsNullOrWhiteSpace(connectionName) ? L.Text("Conexão RDP") : connectionName.Trim(),
            environment,
            (endpoint ?? string.Empty).Trim(),
            DateTime.UtcNow);

        _sessions[processId] = session;

        // Reforço assíncrono do título da janela TscShellContainerClass para este PID específico
        _ = ReinforceWindowTitleLoopAsync(session);

        EnsurePollingStarted();
    }

    public bool UntrackSession(int processId)
    {
        var removed = _sessions.TryRemove(processId, out _);
        if (_sessions.IsEmpty)
            StopPollingAndHideBanner();
        return removed;
    }

    private void EnsurePollingStarted()
    {
        Dispatcher? dispatcher;
        lock (_sync)
        {
            if (_disposed) return;
            dispatcher = _uiDispatcher ?? Application.Current?.Dispatcher;
        }
        if (dispatcher == null) return;

        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed || _sessions.IsEmpty)
                return;

            if (_pollTimer == null)
            {
                _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _pollTimer.Tick += OnPollTick;
            }

            if (!_pollTimer.IsEnabled)
                _pollTimer.Start();
        }));
    }

    private void StopPollingAndHideBanner()
    {
        Dispatcher? dispatcher;
        lock (_sync)
        {
            dispatcher = _uiDispatcher ?? Application.Current?.Dispatcher;
        }
        if (dispatcher == null) return;

        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _pollTimer?.Stop();
            HideBannerOnUiThread();
        }));
    }

    private async Task ReinforceWindowTitleLoopAsync(TrackedRdpSession session)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var desiredTitle = FormatWindowTitle(session.ConnectionName, session.Endpoint);
        try
        {
            for (var attempt = 0; attempt < 25 && !_disposed; attempt++)
            {
                await Task.Delay(attempt < 5 ? 400 : 800).ConfigureAwait(false);

                if (!_sessions.ContainsKey(session.ProcessId) || !IsProcessAlive(session.ProcessId))
                {
                    UntrackSession(session.ProcessId);
                    return;
                }

                var hwnd = FindMainRdpWindowForProcess(session.ProcessId);
                if (hwnd == IntPtr.Zero)
                    continue;

                var currentTitle = GetWindowTextSafe(hwnd);
                if (!currentTitle.Contains(session.ConnectionName, StringComparison.OrdinalIgnoreCase))
                {
                    NativeMethods.SetWindowTextW(hwnd, desiredTitle);
                }
            }
        }
        catch
        {
            // Melhor esforço — nunca deve interromper o fluxo do usuário
        }
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            HideBannerOnUiThread();
            _pollTimer?.Stop();
            return;
        }

        // Remove sessões encerradas
        foreach (var kv in _sessions)
        {
            if (!IsProcessAlive(kv.Key))
                _sessions.TryRemove(kv.Key, out _);
        }

        if (_sessions.IsEmpty)
        {
            HideBannerOnUiThread();
            _pollTimer?.Stop();
            return;
        }

        if (!_isOverlayEnabled())
        {
            HideBannerOnUiThread();
            return;
        }

        var fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero)
        {
            HideBannerOnUiThread();
            return;
        }

        NativeMethods.GetWindowThreadProcessId(fg, out var fgPid);
        if (fgPid == 0 || !_sessions.TryGetValue((int)fgPid, out var session))
        {
            HideBannerOnUiThread();
            return;
        }

        var className = GetWindowClassNameSafe(fg);
        if (!string.Equals(className, "TscShellContainerClass", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(className, "BBarWindowClass", StringComparison.OrdinalIgnoreCase))
        {
            HideBannerOnUiThread();
            return;
        }

        // Garante título da janela atualizado mesmo após reconexão/redirecionamento
        if (string.Equals(className, "TscShellContainerClass", StringComparison.OrdinalIgnoreCase))
        {
            var title = GetWindowTextSafe(fg);
            if (!title.Contains(session.ConnectionName, StringComparison.OrdinalIgnoreCase))
                NativeMethods.SetWindowTextW(fg, FormatWindowTitle(session.ConnectionName, session.Endpoint));
        }

        if (!TryGetFullscreenMonitorRect(fg, out var monitorRect))
        {
            // Em modo janela o próprio título da janela já exibe o nome cadastrado
            HideBannerOnUiThread();
            return;
        }

        ShowOrUpdateBannerOnUiThread(session, monitorRect);
    }

    private void ShowOrUpdateBannerOnUiThread(TrackedRdpSession session, NativeMethods.RECT monitorRect)
    {
        if (_bannerWindow == null)
        {
            _bannerWindow = new RdpSessionBannerWindow();
        }

        if (_currentBannerPid != session.ProcessId || !_bannerWindow.IsVisible)
        {
            _bannerWindow.UpdateContent(session.ConnectionName, session.Environment, session.Endpoint);
            _currentBannerPid = session.ProcessId;
        }

        _bannerWindow.PositionOnMonitorTopLeft(monitorRect.Left, monitorRect.Top);
        if (!_bannerWindow.IsVisible)
            _bannerWindow.Show();
    }

    private void HideBannerOnUiThread()
    {
        _currentBannerPid = 0;
        if (_bannerWindow is { IsVisible: true })
            _bannerWindow.Hide();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sessions.Clear();

        var dispatcher = _uiDispatcher ?? Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.HasShutdownStarted)
        {
            try
            {
                dispatcher.Invoke(() =>
                {
                    _pollTimer?.Stop();
                    _bannerWindow?.Close();
                    _bannerWindow = null;
                });
            }
            catch { }
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr FindMainRdpWindowForProcess(int pid)
    {
        var found = IntPtr.Zero;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid != (uint)pid || !NativeMethods.IsWindowVisible(hwnd))
                return true;

            var cls = GetWindowClassNameSafe(hwnd);
            if (string.Equals(cls, "TscShellContainerClass", StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool TryGetFullscreenMonitorRect(IntPtr hwnd, out NativeMethods.RECT monitorRect)
    {
        monitorRect = default;
        if (!NativeMethods.GetWindowRect(hwnd, out var winRect))
            return false;

        var hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (hMon == IntPtr.Zero)
            return false;

        var info = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hMon, ref info))
            return false;

        monitorRect = info.rcMonitor;
        var winWidth = winRect.Right - winRect.Left;
        var winHeight = winRect.Bottom - winRect.Top;
        var monWidth = monitorRect.Right - monitorRect.Left;
        var monHeight = monitorRect.Bottom - monitorRect.Top;

        return winWidth >= monWidth - 16 && winHeight >= monHeight - 16;
    }

    private static string GetWindowClassNameSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        var len = NativeMethods.GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    private static string GetWindowTextSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        var len = NativeMethods.GetWindowTextW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    /// <summary>
    /// Pílula discreta, click-through e sem foco exibida no topo da sessão WTS em tela inteira.
    /// </summary>
    private sealed class RdpSessionBannerWindow : Window
    {
        private readonly Border _envBadge;
        private readonly TextBlock _envText;
        private readonly TextBlock _nameText;
        private readonly TextBlock _endpointText;

        public RdpSessionBannerWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            IsHitTestVisible = false;

            _envText = new TextBlock
            {
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            };

            _envBadge = new Border
            {
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = _envText
            };

            _nameText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 340,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            _endpointText = new TextBlock
            {
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };

            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(_envBadge);
            stack.Children.Add(_nameText);
            stack.Children.Add(_endpointText);

            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(215, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(170, 148, 163, 184)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(0, 0, 6, 6),
                Padding = new Thickness(10, 4, 10, 4),
                Child = stack
            };

            SourceInitialized += (_, _) => ApplyClickThroughExtendedStyle();
        }

        public void UpdateContent(string name, EnvironmentType env, string endpoint)
        {
            var tag = FormatEnvironmentTag(env);
            if (string.IsNullOrEmpty(tag))
            {
                _envBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                _envBadge.Visibility = Visibility.Visible;
                _envText.Text = tag;
                _envBadge.Background = env switch
                {
                    EnvironmentType.Production => new SolidColorBrush(Color.FromRgb(220, 38, 38)),
                    EnvironmentType.Staging => new SolidColorBrush(Color.FromRgb(217, 119, 6)),
                    EnvironmentType.Testing => new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    _ => new SolidColorBrush(Color.FromRgb(16, 185, 129))
                };
            }

            _nameText.Text = name;
            _endpointText.Text = string.IsNullOrWhiteSpace(endpoint) ? string.Empty : $"• {endpoint}";
            _endpointText.Visibility = string.IsNullOrWhiteSpace(endpoint) ? Visibility.Collapsed : Visibility.Visible;
        }

        public void PositionOnMonitorTopLeft(int monitorLeftPx, int monitorTopPx)
        {
            var dpiScaleX = 1.0;
            var dpiScaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
                dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
            }

            Left = (monitorLeftPx / dpiScaleX) + 12;
            Top = (monitorTopPx / dpiScaleY);
        }

        private void ApplyClickThroughExtendedStyle()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var exStyle = NativeMethods.GetWindowLongPtrW(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            exStyle |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtrW(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
        }
    }

    private static class NativeMethods
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TRANSPARENT = 0x00000020L;
        public const long WS_EX_TOOLWINDOW = 0x00000080L;
        public const long WS_EX_NOACTIVATE = 0x08000000L;
        public const uint MONITOR_DEFAULTTONEAREST = 2;

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowTextW(IntPtr hWnd, string lpString);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    }
}
