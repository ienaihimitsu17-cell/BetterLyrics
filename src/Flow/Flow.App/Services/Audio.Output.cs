using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>A speaker, headset or other playback device Windows can send sound to.</summary>
/// <param name="Kind">"speaker", "headphones", "display" or "other" (only picks the icon).</param>
internal sealed record OutputDevice(string Id, string Name, string Kind, bool IsDefault);

/// <summary>
/// Which playback device the music (Pear) uses. Flow sets Pear's own entry in Windows' per-app list
/// ("Settings › System › Sound › Volume mixer › Output device"), so games, Discord and every other app
/// keep their device. The Windows call behind that list is not a published API, so it always runs in a
/// short-lived helper process (Flow.exe --audio-route): if a future Windows changes it, only the helper
/// fails and Flow keeps playing.
/// </summary>
internal static partial class Audio
{
    // ---------------------------------------------------------------- device list
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey(Guid format, int id)
    {
        public Guid Format = format;
        public int Id = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
        [FieldOffset(8)] public uint UInt;
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);

    static readonly Guid DeviceProperties = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    static readonly Guid EndpointProperties = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e");
    const int VT_LPWSTR = 31, VT_UI4 = 19;

    static (string? Name, int FormFactor) Describe(IMMDevice device)
    {
        if (device.OpenPropertyStore(0 /* STGM_READ */, out var ptr) != 0 || ptr == 0) return (null, -1);
        IPropertyStore? store = null;
        try
        {
            store = (IPropertyStore)Marshal.GetObjectForIUnknown(ptr);
            string? name = null;
            var form = -1;
            var key = new PropertyKey(DeviceProperties, 14); // PKEY_Device_FriendlyName
            if (store.GetValue(ref key, out var value) == 0)
            {
                if (value.Type == VT_LPWSTR && value.Pointer != 0) name = Marshal.PtrToStringUni(value.Pointer);
                PropVariantClear(ref value);
            }
            key = new PropertyKey(EndpointProperties, 0); // PKEY_AudioEndpoint_FormFactor
            if (store.GetValue(ref key, out value) == 0)
            {
                if (value.Type == VT_UI4) form = (int)value.UInt;
                PropVariantClear(ref value);
            }
            return (name, form);
        }
        catch (Exception) { return (null, -1); }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
            Marshal.Release(ptr);
        }
    }

    // EndpointFormFactor: 1 speakers, 2 line level, 3 headphones, 5 headset, 8 S/PDIF, 9 HDMI/DisplayPort.
    internal static string KindOf(int formFactor) => formFactor switch
    {
        1 or 2 or 8 => "speaker",
        3 or 5 or 6 => "headphones",
        9 => "display",
        _ => "other",
    };

    /// <summary>Playback devices that are plugged in and enabled, default first. Never throws.</summary>
    public static List<OutputDevice> OutputDevices()
    {
        List<OutputDevice> list = [];
        if (!OperatingSystem.IsWindows()) return list;
        IMMDeviceEnumerator? en = null;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            string? defaultId = null;
            if (en.GetDefaultAudioEndpoint(eRender, eMultimedia, out var def) == 0)
            {
                defaultId = DeviceId(def);
                Marshal.ReleaseComObject(def);
            }
            if (en.EnumAudioEndpoints(eRender, 1 /* DEVICE_STATE_ACTIVE */, out var devices) != 0) return list;
            try
            {
                devices.GetCount(out var count);
                for (var i = 0; i < count; i++)
                {
                    devices.Item(i, out var device);
                    try
                    {
                        var id = DeviceId(device);
                        if (id == null) continue;
                        var (name, form) = Describe(device);
                        list.Add(new OutputDevice(id, string.IsNullOrWhiteSpace(name) ? "이름 없는 장치" : name, KindOf(form), id == defaultId));
                    }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(devices); }
        }
        catch (Exception ex) { Log.Write($"output devices unavailable: {ex.Message}"); }
        finally { if (en != null) Marshal.ReleaseComObject(en); }
        return list.OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name, StringComparer.CurrentCulture).ToList();
    }

    // ---------------------------------------------------------------- the music's device for loopback
    /// <summary>The device the music was sent to (null = Windows' default). The A-mode background and song
    /// recognition listen to this device, so they keep working when the music goes to headphones.</summary>
    public static volatile string? MusicDevice;

    static IMMDevice? MusicSpeakers()
    {
        var id = MusicDevice;
        if (id == null) return DefaultSpeakers();
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                if (en.GetDevice(id, out var dev) == 0)
                {
                    if (dev.GetState(out var state) == 0 && state == 1) return dev;
                    Marshal.ReleaseComObject(dev);
                }
            }
            finally { Marshal.ReleaseComObject(en); }
        }
        catch (Exception) { }
        return DefaultSpeakers(); // unplugged: Windows plays it on the default device too
    }

    // ---------------------------------------------------------------- device change notifications
    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, int state);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? id);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
    }

    sealed class DeviceWatcher : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string id, int state) { Changed(); return 0; }
        public int OnDeviceAdded(string id) { Changed(); return 0; }
        public int OnDeviceRemoved(string id) { Changed(); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string? id) { if (flow == eRender) Changed(); return 0; }
        public int OnPropertyValueChanged(string id, PropertyKey key) => 0; // fires constantly (volume, jack…)
    }

    static IMMDeviceEnumerator? _watchEnumerator;
    static nint _watchPointer;
    static DeviceWatcher? _watcher;
    static int _changePending;

    /// <summary>Raised on the UI thread (at most every 300 ms) when devices are plugged in, removed, or the default changes.</summary>
    public static event Action? OutputDevicesChanged;

    // Windows calls from its own threads and expects a quick return: hop to the UI thread, merge bursts.
    static void Changed()
    {
        if (Interlocked.Exchange(ref _changePending, 1) == 1) return;
        UiThread.After(TimeSpan.FromMilliseconds(300), () =>
        {
            Interlocked.Exchange(ref _changePending, 0);
            OutputDevicesChanged?.Invoke();
        });
    }

    public static void WatchOutputDevices()
    {
        if (_watcher != null || !OperatingSystem.IsWindows()) return;
        try
        {
            _watchEnumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            _watcher = new DeviceWatcher();
            _watchPointer = Marshal.GetComInterfaceForObject(_watcher, typeof(IMMNotificationClient));
            var hr = _watchEnumerator.RegisterEndpointNotificationCallback(_watchPointer);
            if (hr != 0) throw new COMException("register failed", hr);
        }
        catch (Exception ex)
        {
            Log.Write($"output device watch unavailable: {ex.Message}");
            StopWatchingOutputDevices();
        }
    }

    public static void StopWatchingOutputDevices()
    {
        try { if (_watchEnumerator != null && _watchPointer != 0) _watchEnumerator.UnregisterEndpointNotificationCallback(_watchPointer); }
        catch (Exception) { }
        if (_watchPointer != 0) Marshal.Release(_watchPointer);
        if (_watchEnumerator != null) Marshal.ReleaseComObject(_watchEnumerator);
        _watchPointer = 0;
        _watchEnumerator = null;
        _watcher = null;
    }

    // ---------------------------------------------------------------- per-app device (helper process)
    const string MmDevApiPrefix = @"\\?\SWD#MMDEVAPI#";
    const string RenderInterface = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    internal static string PackDeviceId(string id) => MmDevApiPrefix + id + RenderInterface;

    internal static string? UnpackDeviceId(string? packed)
    {
        if (string.IsNullOrEmpty(packed)) return null;
        var s = packed;
        if (s.StartsWith(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase)) s = s[MmDevApiPrefix.Length..];
        var hash = s.IndexOf("#{", StringComparison.Ordinal);
        if (hash >= 0) s = s[..hash];
        return s.Length == 0 ? null : s;
    }

    /// <summary>
    /// Runs Flow.exe --audio-route in its own process: sets (device id, or null for "follow Windows") or,
    /// with <paramref name="read"/>, reads the device Windows keeps for Pear. Returns the helper's output
    /// line, "" for "no own device", or null when the helper failed or timed out.
    /// </summary>
    /// <summary>What <see cref="RouteAsync"/> returns when the helper did not answer in time.</summary>
    public const string RouteTimedOut = "\u0000timeout";

    static readonly HashSet<Process> Helpers = [];

    /// <summary>Flow is quitting: no helper may outlive it.</summary>
    public static void KillRouteHelpers()
    {
        lock (Helpers)
        {
            foreach (var p in Helpers) { try { p.Kill(); } catch (Exception) { } }
            Helpers.Clear();
        }
    }

    public static async Task<string?> RouteAsync(IReadOnlyCollection<int> pids, string? device, bool read, int timeoutMs = 5000)
    {
        if (pids.Count == 0 || Environment.ProcessPath is not { } exe) return null;
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        psi.ArgumentList.Add("--audio-route");
        psi.ArgumentList.Add(read ? "get" : "set");
        psi.ArgumentList.Add(read ? "-" : device ?? "default");
        foreach (var pid in pids) psi.ArgumentList.Add(pid.ToString());
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return null;
            lock (Helpers) Helpers.Add(p);
            try
            {
            var output = p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(); } catch (Exception) { }
                Log.Write("output device helper timed out");
                return RouteTimedOut;
            }
            var text = (await output).Trim();
            if (p.ExitCode != 0)
            {
                Log.Write($"output device helper failed ({p.ExitCode}): {text}");
                return null;
            }
            return text;
            }
            finally { lock (Helpers) Helpers.Remove(p); }
        }
        catch (Exception ex)
        {
            Log.Write($"output device helper could not start: {ex.Message}");
            return null;
        }
    }
}

/// <summary>The helper side of <see cref="Audio.RouteAsync"/>: everything that touches the unpublished API.</summary>
internal static class AudioRouteHelper
{
    // Windows 10 21H2 (build 21390) and later, including Windows 11.
    [ComImport, Guid("ab3d4648-e242-459f-b02f-541c70306324"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioPolicyConfig
    {
        // IInspectable
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        // not used here; they only keep the method order
        void AddCtxVolumeChange(); void RemoveCtxVolumeChanged(); void AddRingerVibrateStateChanged(); void RemoveRingerVibrateStateChange();
        void SetVolumeGroupGainForId(); void GetVolumeGroupGainForId(); void GetActiveVolumeGroupForEndpointId(); void GetVolumeGroupsForEndpoint();
        void GetCurrentVolumeContext(); void SetVolumeGroupMuteForId(); void GetVolumeGroupMuteForId(); void SetRingerVibrateState();
        void GetRingerVibrateState(); void SetPreferredChatApplication(); void ResetPreferredChatApplication(); void GetPreferredChatApplication();
        void GetCurrentChatApplications(); void AddChatContextChanged(); void RemoveChatContextChanged();
        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, nint deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out nint deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    // Earlier Windows 10: same methods under another id.
    [ComImport, Guid("2a59116d-6c4f-45e0-a74f-707e3fef9258"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioPolicyConfigDownlevel
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        void AddCtxVolumeChange(); void RemoveCtxVolumeChanged(); void AddRingerVibrateStateChanged(); void RemoveRingerVibrateStateChange();
        void SetVolumeGroupGainForId(); void GetVolumeGroupGainForId(); void GetActiveVolumeGroupForEndpointId(); void GetVolumeGroupsForEndpoint();
        void GetCurrentVolumeContext(); void SetVolumeGroupMuteForId(); void GetVolumeGroupMuteForId(); void SetRingerVibrateState();
        void GetRingerVibrateState(); void SetPreferredChatApplication(); void ResetPreferredChatApplication(); void GetPreferredChatApplication();
        void GetCurrentChatApplications(); void AddChatContextChanged(); void RemoveChatContextChanged();
        [PreserveSig] int SetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, nint deviceId);
        [PreserveSig] int GetPersistedDefaultAudioEndpoint(uint processId, int flow, int role, out nint deviceId);
        [PreserveSig] int ClearAllPersistedApplicationDefaultEndpoints();
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string source, int length, out nint hstring);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase.dll")] static extern unsafe char* WindowsGetStringRawBuffer(nint hstring, out uint length);
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(nint classId, ref Guid iid, out nint factory);

    const int eRender = 0, eConsole = 0, eMultimedia = 1;

    /// <summary>Flow.exe --audio-route set &lt;device|default&gt; &lt;pid…&gt; | get - &lt;pid&gt;. Exit 0 = done.</summary>
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length < 4) return 2;
            var get = args[1] == "get";
            var pids = args.Skip(3).Select(a => uint.TryParse(a, out var p) ? p : 0).Where(p => p != 0).ToArray();
            if (pids.Length == 0) return 2;
            var policy = Open();
            if (get)
            {
                var hr = policy.Read(pids[0], out var id);
                if (hr != 0) { Console.Out.Write($"get 0x{hr:X8}"); return 3; }
                Console.Out.Write(Audio.UnpackDeviceId(id) ?? "");
                return 0;
            }
            var device = args[2] == "default" ? null : args[2];
            nint h = 0;
            if (device != null && WindowsCreateString(Audio.PackDeviceId(device), Audio.PackDeviceId(device).Length, out h) != 0) return 4;
            try
            {
                var ok = 0;
                foreach (var pid in pids)
                    if (policy.Set(pid, eMultimedia, h) == 0 & policy.Set(pid, eConsole, h) == 0) ok++;
                Console.Out.Write($"set {ok}/{pids.Length}");
                return ok > 0 ? 0 : 5;
            }
            finally { if (h != 0) WindowsDeleteString(h); }
        }
        catch (Exception ex)
        {
            Console.Out.Write(ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
    }

    sealed class Policy(Func<uint, int, nint, int> set, Func<uint, (int Hr, nint Id)> get)
    {
        public int Set(uint pid, int role, nint device) => set(pid, role, device);
        public int Read(uint pid, out string? id) { var (hr, h) = get(pid); return Unwrap(hr, h, out id); }
    }

    static Policy Open()
    {
        const string name = "Windows.Media.Internal.AudioPolicyConfig";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out var cls));
        try
        {
            var iid = typeof(IAudioPolicyConfig).GUID;
            if (RoGetActivationFactory(cls, ref iid, out var ptr) == 0 && ptr != 0)
            {
                var f = (IAudioPolicyConfig)Marshal.GetObjectForIUnknown(ptr);
                Marshal.Release(ptr);
                return new Policy((pid, role, h) => f.SetPersistedDefaultAudioEndpoint(pid, eRender, role, h),
                    pid => (f.GetPersistedDefaultAudioEndpoint(pid, eRender, eMultimedia, out var hs), hs));
            }
            iid = typeof(IAudioPolicyConfigDownlevel).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(cls, ref iid, out ptr));
            var d = (IAudioPolicyConfigDownlevel)Marshal.GetObjectForIUnknown(ptr);
            Marshal.Release(ptr);
            return new Policy((pid, role, h) => d.SetPersistedDefaultAudioEndpoint(pid, eRender, role, h),
                pid => (d.GetPersistedDefaultAudioEndpoint(pid, eRender, eMultimedia, out var hs), hs));
        }
        finally { WindowsDeleteString(cls); }
    }

    static unsafe int Unwrap(int hr, nint hstring, out string? id)
    {
        id = null;
        if (hr != 0) return hr;
        if (hstring == 0) return 0;
        try
        {
            var p = WindowsGetStringRawBuffer(hstring, out var length);
            id = p == null ? null : new string(p, 0, (int)length);
        }
        finally { WindowsDeleteString(hstring); }
        return 0;
    }
}
