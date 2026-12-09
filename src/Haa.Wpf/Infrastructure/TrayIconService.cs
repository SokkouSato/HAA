using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Persistent Win32 system tray icon (Shell_NotifyIconW) hooked directly to WPF's MainWindow HwndSource.
/// Supports ShowTrayIcon, MinimizeToTray, left-click restore, right-click themed WPF context menu,
/// explorer.exe TaskbarCreated auto-recovery, and integrated balloon notifications.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_ERROR = 0x00000003;

    private const int WM_APP = 0x8000;
    private const int WM_TRAYCALLBACK = WM_APP + 0x101;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_GETICON = 0x007F;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE = 0x0040;

    private const uint PersistentIconId = 0x48414110;

    private readonly Window _window;
    private readonly Action _onRestore;
    private readonly Func<bool> _isRunningProvider;
    private readonly Action _onToggleRun;
    private readonly Action _onExit;

    private HwndSource? _hwndSource;
    private nint _hwnd;
    private nint _ownedIconHandle;
    private uint _taskbarCreatedMsg;
    private bool _visible;
    private bool _disposed;
    private ContextMenu? _contextMenu;

    public bool IsVisible => _visible;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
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
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, out nint phiconLarge, out nint phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageW(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    public TrayIconService(
        Window window,
        Action onRestore,
        Func<bool> isRunningProvider,
        Action onToggleRun,
        Action onExit)
    {
        _window = window;
        _onRestore = onRestore;
        _isRunningProvider = isRunningProvider;
        _onToggleRun = onToggleRun;
        _onExit = onExit;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
    }

    public void Attach()
    {
        if (_disposed || _hwnd != nint.Zero) return;
        _hwnd = new WindowInteropHelper(_window).Handle;
        if (_hwnd == nint.Zero) return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        _ownedIconHandle = LoadTrayIconHandle();
    }

    public void SetVisible(bool visible, string? tooltip = null)
    {
        if (_disposed) return;
        if (_hwnd == nint.Zero) Attach();
        if (_hwnd == nint.Zero) return;

        var tip = Truncate(string.IsNullOrWhiteSpace(tooltip) ? "HAA" : tooltip.Trim(), 120);
        if (visible)
        {
            var data = BuildBaseData(tip);
            if (!_visible)
            {
                if (Shell_NotifyIconW(NIM_ADD, ref data))
                    _visible = true;
            }
            else
            {
                Shell_NotifyIconW(NIM_MODIFY, ref data);
            }
        }
        else if (_visible)
        {
            RemoveNativeIcon();
        }
    }

    public bool TryShowBalloon(string title, string message, bool isError = false)
    {
        if (_disposed || !_visible || _hwnd == nint.Zero)
            return false;

        var data = BuildBaseData("HAA");
        data.uFlags |= NIF_INFO;
        data.szInfoTitle = Truncate(string.IsNullOrWhiteSpace(title) ? "HAA" : title.Trim(), 60);
        data.szInfo = Truncate((message ?? "").Trim(), 240);
        data.dwInfoFlags = isError ? NIIF_ERROR : NIIF_INFO;
        data.uTimeoutOrVersion = 6000;
        return Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private NOTIFYICONDATA BuildBaseData(string tooltip)
    {
        var icon = _ownedIconHandle;
        if (icon == nint.Zero) icon = SendMessageW(_hwnd, WM_GETICON, 2, 0);
        if (icon == nint.Zero) icon = SendMessageW(_hwnd, WM_GETICON, 0, 0);
        if (icon == nint.Zero) icon = SendMessageW(_hwnd, WM_GETICON, 1, 0);
        if (icon == nint.Zero) icon = LoadIconW(nint.Zero, (nint)32512);

        return new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = PersistentIconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYCALLBACK,
            hIcon = icon,
            szTip = tooltip,
        };
    }

    private nint LoadTrayIconHandle()
    {
        try
        {
            // 1. Prefer embedded resource haa.ico written to temp only if ExtractIconExW fails
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            {
                if (ExtractIconExW(exe, 0, out var hLarge, out var hSmall, 1) > 0)
                {
                    if (hLarge != nint.Zero && hSmall != nint.Zero)
                    {
                        DestroyIcon(hLarge);
                        return hSmall;
                    }
                    if (hSmall != nint.Zero) return hSmall;
                    if (hLarge != nint.Zero) return hLarge;
                }
            }

            // 2. Fallback: load directly from WPF pack resource Assets/haa.ico
            var res = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/haa.ico", UriKind.Absolute));
            if (res?.Stream is not null)
            {
                var tmp = Path.Combine(Path.GetTempPath(), "haa_tray_icon.ico");
                using (var fs = File.Create(tmp))
                    res.Stream.CopyTo(fs);
                var loaded = LoadImageW(nint.Zero, tmp, IMAGE_ICON, 32, 32, LR_LOADFROMFILE | LR_DEFAULTSIZE);
                if (loaded != nint.Zero)
                    return loaded;
            }
        }
        catch
        {
        }
        return nint.Zero;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg && _visible)
        {
            // Explorer restarted: re-add persistent tray icon automatically.
            _visible = false;
            SetVisible(true);
            return nint.Zero;
        }

        if (msg == WM_TRAYCALLBACK)
        {
            var eventCode = (int)(lParam.ToInt64() & 0xFFFF);
            if (eventCode == WM_LBUTTONUP || eventCode == WM_LBUTTONDBLCLK)
            {
                _window.Dispatcher.BeginInvoke(_onRestore);
                handled = true;
            }
            else if (eventCode == WM_RBUTTONUP || eventCode == WM_CONTEXTMENU)
            {
                _window.Dispatcher.BeginInvoke(ShowContextMenu);
                handled = true;
            }
        }

        return nint.Zero;
    }

    private void ShowContextMenu()
    {
        if (_disposed) return;

        var menu = new ContextMenu
        {
            Placement = PlacementMode.AbsolutePoint,
            StaysOpen = false,
        };

        var showItem = new MenuItem { Header = "显示主窗口" };
        showItem.Click += (_, _) => _onRestore();
        menu.Items.Add(showItem);

        var runItem = new MenuItem { Header = _isRunningProvider() ? "停止运行" : "Link Start!" };
        runItem.Click += (_, _) => _onToggleRun();
        menu.Items.Add(runItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "退出 HAA" };
        exitItem.Click += (_, _) => _onExit();
        menu.Items.Add(exitItem);

        if (GetCursorPos(out var pt))
        {
            var dpi = VisualTreeHelper.GetDpi(_window);
            menu.HorizontalOffset = pt.X / dpi.DpiScaleX;
            menu.VerticalOffset = pt.Y / dpi.DpiScaleY;
        }

        _contextMenu = menu;
        SetForegroundWindow(_hwnd);
        menu.IsOpen = true;
    }

    private void RemoveNativeIcon()
    {
        if (!_visible || _hwnd == nint.Zero) return;
        try
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = PersistentIconId,
            };
            Shell_NotifyIconW(NIM_DELETE, ref data);
        }
        catch
        {
        }
        finally
        {
            _visible = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveNativeIcon();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        if (_ownedIconHandle != nint.Zero)
        {
            DestroyIcon(_ownedIconHandle);
            _ownedIconHandle = nint.Zero;
        }
        _contextMenu = null;
    }

    private static string Truncate(string text, int maxLen)
        => text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}
