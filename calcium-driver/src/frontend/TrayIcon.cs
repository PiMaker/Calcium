using System.Runtime.InteropServices;
using Win32.SimpleGui;

internal sealed unsafe partial class TrayIcon : IDisposable
{
    const uint IconId = 1;
    const uint TrayMessage = 0x8001; // WM_APP + 1
    const uint WM_SYSCOMMAND = 0x0112;
    const uint WM_CONTEXTMENU = 0x007B;
    const uint WM_LBUTTONUP = 0x0202;
    const uint SC_MINIMIZE = 0xF020;
    const uint NIN_SELECT = 0x0400;
    const uint NIN_KEYSELECT = 0x0401;
    const int SW_HIDE = 0;

    const uint NIM_ADD = 0;
    const uint NIM_MODIFY = 1;
    const uint NIM_DELETE = 2;
    const uint NIM_SETFOCUS = 3;
    const uint NIM_SETVERSION = 4;
    const uint NIF_MESSAGE = 0x01;
    const uint NIF_ICON = 0x02;
    const uint NIF_TIP = 0x04;
    const uint NIF_SHOWTIP = 0x80;
    const uint NOTIFYICON_VERSION_4 = 4;

    const uint MF_GRAYED = 1;
    const uint MF_SEPARATOR = 0x0800;
    const uint TPM_RIGHTBUTTON = 2;
    const uint TPM_BOTTOMALIGN = 0x20;
    const uint TPM_NONOTIFY = 0x80;
    const uint TPM_RETURNCMD = 0x100;
    const uint CalibrateId = 1;
    const uint QuitId = 2;

    static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

    readonly Window _window;
    readonly nint _icon;
    readonly Func<(string Text, bool CanCalibrate)> _getStatus;
    readonly Action _calibrate;
    bool _registered;
    bool _menuOpen;

    nint Hwnd => _window.Hwnd;

    public TrayIcon(Window window, nint icon, Func<(string Text, bool CanCalibrate)> getStatus, Action calibrate)
    {
        _window = window;
        _icon = icon;
        _getStatus = getStatus;
        _calibrate = calibrate;
    }

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            Dispose();
            return;
        }

        _window.OnNativeMessage = HandleWindowMessage;
        if (!RegisterIcon() && !IsWindowVisible(Hwnd)) RestoreWindow();
    }

    bool TryHideWindow()
    {
        if (!RegisterIcon()) return false;
        if (IsWindowVisible(Hwnd))
            NativeBindings.ShowWindow(Hwnd, SW_HIDE);
        return true;
    }

    void RestoreWindow()
    {
        if (!IsWindowVisible(Hwnd) || NativeBindings.IsIconic(Hwnd))
        {
            // The host's startup flags can override its first ShowWindow call.
            _window.State = Window.WindowState.Normal;
            _window.State = Window.WindowState.Normal;
        }
        SetForegroundWindow(Hwnd);
    }

    NotifyIconData IconData() => new() { Size = (uint)sizeof(NotifyIconData), Window = Hwnd, Id = IconId };

    bool RegisterIcon()
    {
        if (_icon == 0) return false;

        var data = IconData();
        data.Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.Callback = TrayMessage;
        data.Icon = _icon;
        "Calcium".AsSpan().CopyTo(new Span<char>(data.Tooltip, 128));
        // Explorer can drop its registration before the TaskbarCreated broadcast reaches us.
        if (_registered && Shell_NotifyIconW(NIM_MODIFY, &data)) return true;

        _registered = false;
        if (Shell_NotifyIconW(NIM_ADD, &data))
        {
            data.Version = NOTIFYICON_VERSION_4;
            if (Shell_NotifyIconW(NIM_SETVERSION, &data))
            {
                _registered = true;
                return true;
            }

            Shell_NotifyIconW(NIM_DELETE, &data);
        }

        Utilities.Log("Could not register the Calcium tray icon.");
        return false;
    }

    void RemoveIcon()
    {
        if (!_registered) return;
        _registered = false;
        var data = IconData();
        Shell_NotifyIconW(NIM_DELETE, &data);
    }

    void ShowMenu()
    {
        if (_menuOpen) return;
        nint menu = CreatePopupMenu();
        if (menu == 0) return;

        uint command;
        try
        {
            var (status, canCalibrate) = _getStatus();
            if (!AppendMenuW(menu, MF_GRAYED, 0, status) ||
                !AppendMenuW(menu, MF_SEPARATOR, 0, null) ||
                !AppendMenuW(menu, canCalibrate ? 0u : MF_GRAYED, CalibrateId, "Calibrate") ||
                !AppendMenuW(menu, 0, QuitId, "Quit"))
                return;

            uint flags = TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD;
            var id = new NotifyIconIdentifier { Size = (uint)sizeof(NotifyIconIdentifier), Window = Hwnd, Id = IconId };
            int x, y;
            if (Shell_NotifyIconGetRect(&id, out var rect) >= 0)
            {
                x = rect.Left;
                y = rect.Top;
                flags |= TPM_BOTTOMALIGN;
            }
            else
            {
                if (!GetCursorPos(out var cursor)) return;
                x = cursor.X;
                y = cursor.Y;
            }

            SetForegroundWindow(Hwnd);
            _menuOpen = true;
            command = TrackPopupMenu(menu, flags, x, y, 0, Hwnd, 0);
        }
        finally
        {
            _menuOpen = false;
            DestroyMenu(menu);
            // Let Windows switch back to the owner so the next tray menu opens normally.
            if (_registered) NativeBindings.PostMessageW(Hwnd, 0, 0, 0); // WM_NULL
        }

        if (!_registered) return; // the window can close inside the native menu loop
        switch (command)
        {
            case CalibrateId:
                _calibrate();
                RestoreWindow();
                break;
            case QuitId:
                RestoreWindow();
                NativeBindings.PostMessageW(Hwnd, NativeBindings.WM_CLOSE, 0, 0);
                break;
            default:
                var data = IconData();
                Shell_NotifyIconW(NIM_SETFOCUS, &data);
                break;
        }
    }

    bool HandleWindowMessage(uint message, nint wParam, nint lParam)
    {
        try
        {
            if (message == TrayMessage && _registered && ((nuint)lParam >> 16 & 0xFFFF) == IconId)
            {
                switch ((uint)lParam & 0xFFFF)
                {
                    case WM_LBUTTONUP:
                    case NIN_SELECT:
                    case NIN_KEYSELECT:
                        RestoreWindow();
                        break;
                    case WM_CONTEXTMENU:
                        ShowMenu();
                        break;
                }
                return true;
            }

            if (message == WM_SYSCOMMAND && ((uint)wParam & 0xFFF0) == SC_MINIMIZE)
                return TryHideWindow();

            if (message == NativeBindings.WM_DESTROY)
                Dispose();
            else if (message == NativeBindings.WM_CLOSE && _menuOpen)
                EndMenu();
            else if (message == TaskbarCreated && TaskbarCreated != 0 && !RegisterIcon() && !IsWindowVisible(Hwnd))
                RestoreWindow();
        }
        catch (Exception ex)
        {
            Utilities.Log($"Calcium tray error: {ex.Message}");
        }
        return false;
    }

    public void Dispose()
    {
        _window.OnNativeMessage = null;
        if (_menuOpen) EndMenu();
        RemoveIcon();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        public fixed char Tooltip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid ItemGuid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid ItemGuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Point
    {
        public int X, Y;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, NotifyIconData* data);

    [LibraryImport("shell32.dll")]
    private static partial int Shell_NotifyIconGetRect(NotifyIconIdentifier* id, out RECT rect);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string message);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string text);

    [LibraryImport("user32.dll")]
    private static partial uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);
}
