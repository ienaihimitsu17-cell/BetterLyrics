using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>A native popup menu item. Id 0 = separator.</summary>
internal sealed record MenuItem(int Id, string Text, bool Checked = false, bool Enabled = true, IReadOnlyList<MenuItem>? Children = null)
{
    public static readonly MenuItem Separator = new(0, "");
}

internal static class PopupMenu
{
    /// <summary>Shows a native menu at the cursor and returns the chosen id (0 = nothing).</summary>
    public static int Show(nint owner, IEnumerable<MenuItem> items)
    {
        var menu = Build(items);
        try
        {
            Native.GetCursorPos(out var pt);
            Native.SetForegroundWindow(owner); // otherwise the menu doesn't close when clicking elsewhere
            var id = Native.TrackPopupMenuEx(menu, Native.TPM_RETURNCMD | Native.TPM_RIGHTBUTTON | Native.TPM_BOTTOMALIGN, pt.X, pt.Y, owner, 0);
            Native.PostMessage(owner, Native.WM_NULL, 0, 0);
            return id;
        }
        finally { Native.DestroyMenu(menu); }
    }

    static nint Build(IEnumerable<MenuItem> items)
    {
        var menu = Native.CreatePopupMenu();
        foreach (var it in items)
        {
            if (it.Id == 0 && it.Children == null) { Native.AppendMenu(menu, Native.MF_SEPARATOR, 0, null); continue; }
            var flags = Native.MF_STRING | (it.Checked ? Native.MF_CHECKED : 0) | (it.Enabled ? 0 : Native.MF_GRAYED);
            if (it.Children != null) Native.AppendMenu(menu, flags | Native.MF_POPUP, Build(it.Children), it.Text);
            else Native.AppendMenu(menu, flags, it.Id, it.Text);
        }
        return menu;
    }
}

/// <summary>Flow's tray icon. Left click and right click both raise events; the app decides what to show.</summary>
internal sealed class Tray : IDisposable
{
    const uint CallbackMessage = Native.WM_APP + 1;
    readonly MessageWindow _host;
    readonly uint _taskbarCreated;
    readonly nint _icon;
    string _tip = "Flow";
    bool _added;

    public event Action? ShellRestarted;
    public event Action? LeftClick;
    public event Action? RightClick;

    public Tray(MessageWindow host)
    {
        _host = host;
        _taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
        _icon = Native.LoadImage(0, FlowPaths.Asset("Flow.ico"), Native.IMAGE_ICON,
            Native.GetSystemMetrics(49 /* SM_CXSMICON */), Native.GetSystemMetrics(50), Native.LR_LOADFROMFILE);
        _host.Message += OnMessage;
        Add();
    }

    Native.NOTIFYICONDATA Data(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<Native.NOTIFYICONDATA>(),
        hWnd = _host.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
        uVersion = Native.NOTIFYICON_VERSION_4,
    };

    void Add()
    {
        var d = Data(Native.NIF_MESSAGE | Native.NIF_ICON | Native.NIF_TIP | Native.NIF_SHOWTIP);
        _added = Native.Shell_NotifyIcon(Native.NIM_ADD, ref d);
        Native.Shell_NotifyIcon(Native.NIM_SETVERSION, ref d);
    }

    public void SetTooltip(string text)
    {
        _tip = text.Length > 120 ? text[..120] : text;
        if (!_added) return;
        var d = Data(Native.NIF_TIP | Native.NIF_SHOWTIP);
        Native.Shell_NotifyIcon(Native.NIM_MODIFY, ref d);
    }

    bool OnMessage(uint msg, nint wParam, nint lParam)
    {
        if (_taskbarCreated != 0 && msg == _taskbarCreated) { Add(); ShellRestarted?.Invoke(); return false; }
        if (msg != CallbackMessage) return false;
        // NOTIFYICON_VERSION_4: the event is in the low word of lParam.
        switch ((uint)(lParam & 0xFFFF))
        {
            case Native.WM_LBUTTONUP: LeftClick?.Invoke(); return true;
            case Native.WM_CONTEXTMENU: RightClick?.Invoke(); return true; // v4 sends this once per right click
        }
        return false;
    }

    public void Dispose()
    {
        var d = Data(0);
        Native.Shell_NotifyIcon(Native.NIM_DELETE, ref d);
    }
}
