using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>
/// Windows' own audio (Core Audio): the speaker volume shown in the media flyout, and a copy of what the
/// speakers play ("loopback") for the moving A-mode background and for recognizing a song.
/// Nothing is recorded to disk and nothing leaves the PC except the short fingerprint sent when the user
/// asks to recognize a song.
/// </summary>
internal static partial class Audio
{
    // ---------------------------------------------------------------- COM declarations (vtable order matters)
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(nint client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(nint client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out nint properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid context);
        [PreserveSig] int VolumeStepDown(ref Guid context);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
        [PreserveSig] int GetVolumeRange(out float minDb, out float maxDb, out float incrementDb);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(nint notifyData);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, nint format, nint sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, nint format, out nint closest);
        [PreserveSig] int GetMixFormat(out nint format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    const int CLSCTX_ALL = 23;
    const int eRender = 0, eMultimedia = 1;

    static IMMDevice? DefaultSpeakers()
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try { return en.GetDefaultAudioEndpoint(eRender, eMultimedia, out var dev) == 0 ? dev : null; }
            finally { Marshal.ReleaseComObject(en); }
        }
        catch (Exception) { return null; }
    }

    static string? DeviceId(IMMDevice dev)
    {
        try { return dev.GetId(out var id) == 0 ? id : null; }
        catch (Exception) { return null; }
    }

    // ---------------------------------------------------------------- speaker volume
    static string? _endpointId;
    static IAudioEndpointVolume? _endpoint;
    static VolumeCallback? _callback;

    /// <summary>Raised (on the UI thread) when the Windows speaker volume or mute changes, from anywhere.</summary>
    public static event Action? SpeakerVolumeChanged;

    sealed class VolumeCallback : IAudioEndpointVolumeCallback
    {
        public int OnNotify(nint notifyData) { UiThread.Run(() => SpeakerVolumeChanged?.Invoke()); return 0; }
    }

    static IAudioEndpointVolume? Endpoint()
    {
        if (_endpoint != null) return _endpoint;
        IMMDevice? dev = null;
        try
        {
            dev = DefaultSpeakers();
            if (dev == null) return null;
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iid, CLSCTX_ALL, 0, out var o) != 0) return null;
            _endpointId = DeviceId(dev);
            _endpoint = (IAudioEndpointVolume)o;
            _callback = new VolumeCallback();
            if (_endpoint.RegisterControlChangeNotify(_callback) != 0) _callback = null;
            return _endpoint;
        }
        catch (Exception ex) { Log.Write($"speaker volume unavailable: {ex.Message}"); return null; }
        finally { if (dev != null) Marshal.ReleaseComObject(dev); }
    }

    static void DropEndpoint()
    {
        if (_endpoint == null) return;
        try { if (_callback != null) _endpoint.UnregisterControlChangeNotify(_callback); }
        catch (Exception) { }
        Marshal.ReleaseComObject(_endpoint);
        _endpoint = null;
        _callback = null;
        _endpointId = null;
    }

    static void CheckEndpoint(string? id)
    {
        if (_callback != null && id != null && id == _endpointId) return;
        DropEndpoint();
        if (id != null) Endpoint();
    }

    // While paused no loopback is watching for an output switch. Use the existing
    // health tick and never wait for a slow driver on the UI thread.
    static bool _checking;
    public static async Task CheckSpeakersAsync()
    {
        if (_checking || !OperatingSystem.IsWindows()) return;
        _checking = true;
        try
        {
            var id = await Task.Run(() =>
            {
                var dev = DefaultSpeakers();
                if (dev == null) return null;
                try { return DeviceId(dev); }
                finally { Marshal.ReleaseComObject(dev); }
            });
            CheckEndpoint(id);
        }
        catch (Exception ex) { Log.Write($"speaker check failed: {ex.Message}"); }
        finally { _checking = false; }
    }

    /// <summary>Starts listening for speaker volume changes (keyboard keys, Bluetooth headphones, the tray…).</summary>
    public static void WatchSpeakerVolume() => Endpoint();

    /// <summary>Speaker volume 0–100 and mute, or null if Windows has no speakers right now.</summary>
    public static (int Level, bool Muted)? SpeakerVolume()
    {
        var ep = Endpoint();
        if (ep == null) return null;
        try
        {
            if (ep.GetMasterVolumeLevelScalar(out var level) != 0 || ep.GetMute(out var muted) != 0)
            {
                DropEndpoint();
                return null;
            }
            return ((int)Math.Round(level * 100), muted);
        }
        catch (Exception) { DropEndpoint(); return null; } // speakers were switched: ask again next time
    }

    // ---------------------------------------------------------------- loopback (what the speakers play)
    /// <summary>
    /// A copy of what the speakers play, as mono samples (−1…1) with their sample rate, delivered on its own
    /// background thread in small blocks. Dispose to stop.
    /// </summary>
    public static Loopback StartLoopback(Action<float[], int, int> onSamples) => new(onSamples);

    // Keep only packet energy for the last few seconds. Squaring before mixing channels
    // avoids reporting silence for out-of-phase stereo. No audio samples are retained.
    internal sealed class MixHistory
    {
        public volatile string? Device;
        readonly Queue<(long At, double Energy, int Count)> _packets = new();
        public void Add(long at, double energy, int count)
        {
            lock (_packets)
            {
                while (_packets.TryPeek(out var p) && p.At < at - 4000) _packets.Dequeue();
                if (count > 0 && double.IsFinite(energy) && energy > count * 1e-10)
                    _packets.Enqueue((at, energy, count));
            }
        }

        public double? At(long at)
        {
            double energy = 0;
            int count = 0;
            lock (_packets)
                foreach (var p in _packets)
                    if (p.At > at - 400 && p.At <= at) { energy += p.Energy; count += p.Count; }
            return count == 0 ? null : 10 * Math.Log10(energy / count);
        }
    }

    internal sealed class Loopback : IDisposable
    {
        public volatile Action<float[], int, int>? OnSamples;
        readonly MixHistory? _history;
        volatile bool _stop;
        public volatile bool Failed;

        public Loopback(Action<float[], int, int>? onSamples, MixHistory? history = null)
        {
            _history = history;
            OnSamples = onSamples;
            // everything Core Audio happens on this one (multithreaded) thread
            new Thread(Run) { IsBackground = true, Name = "Flow loopback", Priority = ThreadPriority.AboveNormal }.Start();
        }

        void Run()
        {
            IAudioClient? client = null;
            IMMDevice? dev = null;
            IAudioCaptureClient? capture = null;
            try
            {
                dev = MusicSpeakers();
                if (dev == null) { Failed = true; return; }
                var iid = typeof(IAudioClient).GUID;
                if (dev.Activate(ref iid, CLSCTX_ALL, 0, out var o) != 0) { Failed = true; return; }
                client = (IAudioClient)o;
                if (client.GetMixFormat(out var fmt) != 0) { Failed = true; return; }
                int channels, rate, bits;
                bool isFloat;
                try
                {
                    // WAVEFORMATEX: tag(2) channels(2) rate(4) bytesPerSec(4) blockAlign(2) bits(2) cbSize(2) [+ extensible]
                    int tag = (ushort)Marshal.ReadInt16(fmt, 0);
                    channels = Marshal.ReadInt16(fmt, 2); rate = Marshal.ReadInt32(fmt, 4); bits = Marshal.ReadInt16(fmt, 14);
                    isFloat = tag == 3;
                    if (tag == 0xFFFE) // WAVE_FORMAT_EXTENSIBLE: the sub-format GUID tells float or PCM
                        isFloat = Marshal.PtrToStructure<Guid>(fmt + 24) == new Guid("00000003-0000-0010-8000-00aa00389b71");
                    if (!isFloat && bits != 16) { Log.Write($"loopback: unsupported format {tag}/{bits}"); Failed = true; return; }
                    const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
                    var hr = client.Initialize(0 /* shared */, AUDCLNT_STREAMFLAGS_LOOPBACK, 2_000_000 /* 200 ms */, 0, fmt, 0);
                    if (hr != 0) { Log.Write($"loopback: initialize failed 0x{hr:X8}"); Failed = true; return; }
                }
                finally { Marshal.FreeCoTaskMem(fmt); }
                // This bounds this capture stream, not Pear's render path or Bluetooth delay.
                if (client.GetStreamLatency(out var latency) == 0)
                    Log.Write($"loopback: maxStreamLatencyMs={latency / 10000d:0.0}");
                var cid = typeof(IAudioCaptureClient).GUID;
                if (client.GetService(ref cid, out var c) != 0) { Failed = true; return; }
                capture = (IAudioCaptureClient)c;
                if (client.Start() != 0) { Failed = true; return; }

                var nextCheck = Environment.TickCount64 + 1500;
                var id = DeviceId(dev);
                if (_history != null) _history.Device = id;
                if (MusicDevice == null) UiThread.Run(() => CheckEndpoint(id));
                var mono = new float[4096];
                while (!_stop)
                {
                    Thread.Sleep(15);
                    if (Environment.TickCount64 >= nextCheck)
                    {
                        nextCheck = Environment.TickCount64 + 1500;
                        var current = MusicSpeakers();
                        try
                        {
                            if (current == null || DeviceId(current) != id)
                            {
                                Log.Write("audio: music endpoint changed, stopping old capture");
                                Failed = true;
                                return;
                            }
                        }
                        finally { if (current != null) Marshal.ReleaseComObject(current); }
                    }
                    while (!_stop)
                    {
                        if (capture.GetNextPacketSize(out var packet) != 0) { Failed = true; return; }
                        if (packet == 0) break;
                        if (capture.GetBuffer(out var data, out var frames, out var flags, out _, out _) != 0) { Failed = true; return; }
                        var n = (int)frames;
                        if (mono.Length < n) mono = new float[n];
                        const uint AUDCLNT_BUFFERFLAGS_SILENT = 2;
                        var consume = OnSamples;
                        if (_history != null)
                        {
                            var count = n * channels;
                            double energy = 0;
                            if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0)
                            {
                                unsafe
                                {
                                    for (var i = 0; i < count; i++)
                                    {
                                        double v = isFloat ? ((float*)data)[i] : ((short*)data)[i] / 32768.0;
                                        energy += v * v;
                                    }
                                }
                            }
                            _history.Add(Environment.TickCount64, energy, count);
                        }
                        if (consume == null) { capture.ReleaseBuffer(frames); continue; }
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) Array.Clear(mono, 0, n);
                        else unsafe
                        {
                            if (isFloat)
                            {
                                var p = (float*)data;
                                for (var i = 0; i < n; i++) { float sum = 0; for (var ch = 0; ch < channels; ch++) sum += p[i * channels + ch]; mono[i] = sum / channels; }
                            }
                            else
                            {
                                var p = (short*)data;
                                for (var i = 0; i < n; i++) { float sum = 0; for (var ch = 0; ch < channels; ch++) sum += p[i * channels + ch] / 32768f; mono[i] = sum / channels; }
                            }
                        }
                        capture.ReleaseBuffer(frames);
                        try { consume(mono, n, rate); } catch (Exception ex) { Log.Write($"loopback consumer failed: {ex.Message}"); }
                    }
                }
            }
            catch (Exception ex) { Log.Write($"loopback failed: {ex.Message}"); Failed = true; }
            finally
            {
                try { client?.Stop(); } catch (Exception) { }
                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                if (dev != null) Marshal.ReleaseComObject(dev);
            }
        }

        public void Dispose() => _stop = true;
    }
}
