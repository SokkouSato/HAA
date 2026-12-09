using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Sends a native Windows 10/11 system Toast notification via Win32 Shell_NotifyIconW (NIF_INFO),
/// which works reliably for unpackaged portable executables without requiring an MSIX AUMID.
/// Automatically removes the temporary tray handle after delivery so no orphan icon lingers.
/// </summary>
internal static class WindowsToastHelper
{
    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_ERROR = 0x00000003;

    private const int WM_GETICON = 0x007F;
    private const nint ICON_SMALL2 = 2;
    private const nint ICON_SMALL = 0;
    private const nint ICON_BIG = 1;
    private const uint ToastIconId = 0x48414102; // distinct from persistent tray icon ID

    private static readonly object Sync = new();
    private static nint _activeHwnd;
    private static bool _iconAdded;
    private static CancellationTokenSource? _cleanupCts;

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageW(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    public static void ShowSystemToast(string title, string message, bool isError = false)
    {
        try
        {
            if (Application.Current?.MainWindow is MainWindow mw && mw.TryShowTrayBalloon(title, message, isError))
                return;

            var win = Application.Current?.MainWindow;
            if (win is null) return;
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == nint.Zero) return;

            var hIcon = SendMessageW(hwnd, WM_GETICON, ICON_SMALL2, 0);
            if (hIcon == nint.Zero) hIcon = SendMessageW(hwnd, WM_GETICON, ICON_SMALL, 0);
            if (hIcon == nint.Zero) hIcon = SendMessageW(hwnd, WM_GETICON, ICON_BIG, 0);
            if (hIcon == nint.Zero) hIcon = LoadIconW(nint.Zero, (nint)32512); // IDI_APPLICATION

            var safeTitle = Truncate(string.IsNullOrWhiteSpace(title) ? "HAA" : title.Trim(), 60);
            var safeMsg = Truncate((message ?? "").Trim(), 240);

            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = hwnd,
                uID = ToastIconId,
                uFlags = NIF_ICON | NIF_TIP | NIF_INFO,
                hIcon = hIcon,
                szTip = "HAA",
                szInfoTitle = safeTitle,
                szInfo = safeMsg,
                dwInfoFlags = isError ? NIIF_ERROR : NIIF_INFO,
                uTimeoutOrVersion = 6000,
            };

            CancellationToken token;
            lock (Sync)
            {
                if (_iconAdded && _activeHwnd != hwnd)
                {
                    RemoveIconLocked();
                }

                if (!_iconAdded)
                {
                    if (Shell_NotifyIconW(NIM_ADD, ref data))
                    {
                        _iconAdded = true;
                        _activeHwnd = hwnd;
                    }
                }
                else
                {
                    Shell_NotifyIconW(NIM_MODIFY, ref data);
                }

                _cleanupCts?.Cancel();
                _cleanupCts?.Dispose();
                _cleanupCts = new CancellationTokenSource();
                token = _cleanupCts.Token;
            }

            _ = Task.Delay(TimeSpan.FromSeconds(8), token).ContinueWith(t =>
            {
                if (t.IsCanceled) return;
                Cleanup();
            }, TaskScheduler.Default);
        }
        catch
        {
            // Never disrupt app execution if OS shell notification is unavailable.
        }
    }

    public static void Cleanup()
    {
        lock (Sync)
        {
            RemoveIconLocked();
        }
    }

    private static void RemoveIconLocked()
    {
        if (!_iconAdded || _activeHwnd == nint.Zero) return;
        try
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _activeHwnd,
                uID = ToastIconId,
            };
            Shell_NotifyIconW(NIM_DELETE, ref data);
        }
        catch
        {
        }
        finally
        {
            _iconAdded = false;
            _activeHwnd = nint.Zero;
        }
    }

    private static string Truncate(string text, int maxLen)
        => text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}
