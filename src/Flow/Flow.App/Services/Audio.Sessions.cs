using System.Runtime.InteropServices;

namespace Flow.Services;

internal static partial class Audio
{
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out int count);
        void Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out int pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        void SetMasterVolume(float gain, nint context);
        void GetMasterVolume(out float gain);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, nint context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    sealed class Session(object control, string id, string? device, bool active, int pid) : IPearSession
    {
        readonly ISimpleAudioVolume _volume = (ISimpleAudioVolume)control;
        public string Id => id;
        public int Pid => pid;
        public string? Device => device;
        public bool Active => active;
        public float Gain { get { _volume.GetMasterVolume(out var gain); return gain; } }
        public bool Muted { get { _volume.GetMute(out var muted); return muted; } }
        public void SetGain(float gain) => _volume.SetMasterVolume(gain, 0);
        public void SetMuted(bool muted) => _volume.SetMute(muted, 0);
        public void Dispose() => Marshal.ReleaseComObject(control);
    }

    // Active render endpoints include the default and any per-app output overrides.
    public static List<IPearSession> PearSessions()
    {
        List<IPearSession> result = [];
        if (!OperatingSystem.IsWindows()) return result;
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            Marshal.ThrowExceptionForHR(en.EnumAudioEndpoints(eRender, 1, out var devices));
            try
            {
                devices.GetCount(out var count);
                for (int i = 0; i < count; i++)
                {
                    devices.Item(i, out var device);
                    try { Collect(device, result); }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(devices); }
            return result;
        }
        catch
        {
            foreach (var s in result) s.Dispose();
            throw;
        }
        finally { Marshal.ReleaseComObject(en); }
    }

    static void Collect(IMMDevice device, List<IPearSession> result)
    {
        var output = DeviceId(device);
        var iid = typeof(IAudioSessionManager2).GUID;
        Marshal.ThrowExceptionForHR(device.Activate(ref iid, CLSCTX_ALL, 0, out var manager));
        try
        {
            ((IAudioSessionManager2)manager).GetSessionEnumerator(out var sessions);
            try
            {
                sessions.GetCount(out var count);
                for (int i = 0; i < count; i++)
                {
                    sessions.GetSession(i, out var control);
                    try
                    {
                        var info = (IAudioSessionControl2)control;
                        // A positive AUDCLNT_S_NO_SINGLE_PROCESS is not exclusive ownership.
                        if (info.GetProcessId(out var pid) != 0 || !IsPear(pid, PearProcess.ExecutablePath, Image, Parent)) continue;
                        info.GetState(out var state);
                        if (state == 2) continue; // expired
                        info.GetSessionInstanceIdentifier(out var id);
                        result.Add(new Session(control, id, output, state == 1, pid));
                        control = null!; // ownership transferred to Session
                    }
                    finally { if (control != null) Marshal.ReleaseComObject(control); }
                }
            }
            finally { Marshal.ReleaseComObject(sessions); }
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    internal static readonly string[] PearNames = ["YouTube Music", "Pear Desktop", "pear-desktop"];

    internal static bool IsPear(int pid, string exe, Func<int, string?> image, Func<int, int> parent) =>
        PearRoot(pid, exe, image, parent) != null;

    // Electron normally reuses the same image. A differently named helper is
    // eligible only inside the verified installation, never an external browser.
    internal static string? PearRoot(int pid, string exe, Func<int, string?> image, Func<int, int> parent)
    {
        for (int depth = 0; pid > 0 && depth < 8; depth++)
        {
            var path = image(pid);
            if (string.IsNullOrEmpty(path)) return null;
            if (string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)) return path;
            if (depth == 0 && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                PearNames.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)) return path;
            if (!path.StartsWith(Path.GetDirectoryName(exe) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;
            pid = parent(pid);
        }
        return null;
    }

    [DllImport("kernel32.dll")] static extern nint OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern unsafe bool QueryFullProcessImageNameW(nint handle, int flags, char* path, ref int size);

    internal static unsafe string? Image(int pid)
    {
        var h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            int size = 1024;
            char* buffer = stackalloc char[size];
            return QueryFullProcessImageNameW(h, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct ProcessEntry
    {
        public uint Size, Usage;
        public int Pid;
        public nuint Heap;
        public uint Module, Threads;
        public int Parent, Priority;
        public uint Flags;
        public fixed char Name[260];
    }

    [DllImport("kernel32.dll")] static extern nint CreateToolhelp32Snapshot(int flags, int pid);
    [DllImport("kernel32.dll")] static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    // A single snapshot for diagnostics, including differently named Electron helpers.
    // Never use this name-only accounting list to authorize a request.
    internal static unsafe HashSet<int> PearProcessIds()
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1) throw new System.ComponentModel.Win32Exception();
        try
        {
            Dictionary<int, int> parents = [];
            HashSet<int> pear = [];
            ProcessEntry entry = new() { Size = (uint)sizeof(ProcessEntry) };
            if (!Process32FirstW(snapshot, ref entry)) throw new System.ComponentModel.Win32Exception();
            do
            {
                parents[entry.Pid] = entry.Parent;
                if (PearNames.Contains(Path.GetFileNameWithoutExtension(new string(entry.Name)), StringComparer.OrdinalIgnoreCase))
                    pear.Add(entry.Pid);
            } while (Process32NextW(snapshot, ref entry));
            IncludeChildren(pear, parents);
            return pear;
        }
        finally { CloseHandle(snapshot); }
    }

    internal static void IncludeChildren(HashSet<int> roots, Dictionary<int, int> parents)
    {
        int count;
        do
        {
            count = roots.Count;
            foreach (var (pid, parent) in parents)
                if (roots.Contains(parent)) roots.Add(pid);
        } while (count != roots.Count);
    }

    internal static unsafe int Parent(int pid)
    {
        var snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == -1) return 0;
        try
        {
            ProcessEntry entry = new() { Size = (uint)sizeof(ProcessEntry) };
            if (Process32FirstW(snapshot, ref entry))
                do { if (entry.Pid == pid) return entry.Parent; } while (Process32NextW(snapshot, ref entry));
            return 0;
        }
        finally { CloseHandle(snapshot); }
    }
}
