using System.Net.Http.Headers;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Flow.Services;

/// <summary>
/// "지금 나오는 곡 찾기": listens to what the speakers play for about 10 seconds, makes the short audio
/// fingerprint Shazam's own app makes (peaks of the spectrum, never the sound itself), and asks Shazam which
/// song it is. The fingerprint follows SongRec / shazamio-core (MIT), the open re-implementations of it.
/// </summary>
internal static class SongRecognizer
{
    public sealed record Match(string Title, string Artist, string? Image, double OffsetSeconds);

    const int Rate = 16000;

    /// <summary>Listens for <paramref name="seconds"/> and asks Shazam. Null: nothing playing or no match.</summary>
    public static async Task<(Match? Match, string? Error)> RecognizeAsync(double seconds, CancellationToken ct)
    {
        var pcm = await ListenAsync(seconds, ct);
        if (pcm == null) return (null, "소리를 들을 수 없었어요");
        if (Loudness(pcm) < 120) return (null, "지금 나오는 소리가 없어요");
        var uri = await Task.Run(() => Fingerprint.DataUri(pcm), ct); // ~1 s of number crunching: off the UI thread
        return await AskShazamAsync(uri, pcm.Length * 1000 / Rate, ct);
    }

    static double Loudness(short[] pcm)
    {
        double sum = 0;
        foreach (var s in pcm) sum += (double)s * s;
        return Math.Sqrt(sum / Math.Max(1, pcm.Length));
    }

    /// <summary>What the speakers play, mono, 16 kHz, 16-bit.</summary>
    static async Task<short[]?> ListenAsync(double seconds, CancellationToken ct)
    {
        var want = (int)(seconds * Rate);
        var output = new List<short>(want + 4096);
        double nextIn = 0;   // where (in input samples) the next 16 kHz sample falls
        long inIndex = 0;
        float prev = 0, lp = 0; // a light low-pass first, so nothing above 8 kHz folds back in
        var done = new TaskCompletionSource();
        using var loop = Audio.StartLoopback((buf, n, rate) =>
        {
            lock (output)
            {
                if (output.Count >= want) return;
                var ratio = (double)rate / Rate;
                var a = (float)(1 - Math.Exp(-2 * Math.PI * 7000.0 / rate));
                for (var i = 0; i < n && output.Count < want; i++, inIndex++)
                {
                    lp += a * (buf[i] - lp);
                    while (nextIn <= inIndex && output.Count < want)
                    {
                        var frac = (float)(nextIn - (inIndex - 1)); // 0…1 between the previous sample and this one
                        var v = prev + (lp - prev) * Math.Clamp(frac, 0f, 1f);
                        output.Add((short)Math.Clamp(v * 32767f, -32768f, 32767f));
                        nextIn += ratio;
                    }
                    prev = lp;
                }
                if (output.Count >= want) done.TrySetResult();
            }
        });
        var until = DateTime.UtcNow.AddSeconds(seconds + 4);
        while (!done.Task.IsCompleted && !loop.Failed && DateTime.UtcNow < until)
        {
            await Task.WhenAny(done.Task, Task.Delay(200, ct));
            ct.ThrowIfCancellationRequested();
        }
        if (loop.Failed) return null;
        lock (output)
        {
            // silence while nothing plays: the loopback delivers nothing, so pad what is missing with silence
            if (output.Count < want / 2) return output.Count == 0 ? new short[want] : output.ToArray();
            return output.ToArray();
        }
    }

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    static async Task<(Match?, string?)> AskShazamAsync(string uri, int sampleMs, CancellationToken ct)
    {
        var url = "https://amp.shazam.com/discovery/v5/ko/KR/iphone/-/tag/" + Guid.NewGuid().ToString().ToUpperInvariant() + "/" + Guid.NewGuid().ToString().ToUpperInvariant()
                  + "?sync=true&webv3=true&sampling=true&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5.1&hidelb=true&video=v3";
        var body = new
        {
            timezone = "Asia/Seoul",
            signature = new { uri, samplems = sampleMs },
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            context = new { },
            geolocation = new { },
        };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            req.Headers.TryAddWithoutValidation("X-Shazam-Platform", "IPHONE");
            req.Headers.TryAddWithoutValidation("X-Shazam-AppVersion", "14.1.0");
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("Accept-Language", "ko");
            req.Headers.TryAddWithoutValidation("User-Agent", "Dalvik/2.1.0 (Linux; U; Android 6.0.1; SM-G920F Build/MMB29K)");
            using var r = await Http.SendAsync(req, ct);
            var text = await r.Content.ReadAsStringAsync(ct);
            if (!r.IsSuccessStatusCode) { Log.Write($"recognize: Shazam answered {(int)r.StatusCode}"); return (null, "곡을 찾는 서버에 닿지 못했어요"); }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("track", out var track)) return (null, "어떤 곡인지 찾지 못했어요");
            string? S(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var image = track.TryGetProperty("images", out var im) ? S(im, "coverarthq") ?? S(im, "coverart") : null;
            double offset = 0;
            if (root.TryGetProperty("matches", out var ms) && ms.ValueKind == JsonValueKind.Array && ms.GetArrayLength() > 0 && ms[0].TryGetProperty("offset", out var off) && off.TryGetDouble(out var o)) offset = o;
            var m = new Match(ExternalText.Decode(S(track, "title")) ?? "", ExternalText.Decode(S(track, "subtitle")) ?? "", image, offset);
            Log.Write($"recognize: {m.Title} - {m.Artist}");
            return (m.Title.Length > 0 ? m : null, m.Title.Length > 0 ? null : "어떤 곡인지 찾지 못했어요");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { Log.Write($"recognize failed: {ex.Message}"); return (null, "곡을 찾는 서버에 닿지 못했어요"); }
    }

    // ================================================================ the fingerprint
    internal static class Fingerprint
    {
        const int FrameLength = 2048, Hop = 128, Bins = FrameLength / 2 + 1, History = 256;
        const int PeakLag = 45, ReferenceLag = 48;
        static readonly int[] FrequencyNeighbours = [2, 3, 6, 9];
        static readonly int[] TimeNeighbours = [4, 7, 14, 21, 28, 35, 42];
        static readonly int[] SpreadBack = [1, 3, 6];
        const float MinPeakPower = 1f / 64f;

        sealed record Peak(uint Frame, ushort Magnitude, ushort RefinedBin);

        public static string DataUri(short[] pcm) => "data:audio/vnd.shazam.sig;base64," + Convert.ToBase64String(Encode(Peaks(pcm), (uint)pcm.Length));

        static readonly float[] Window = Enumerable.Range(1, FrameLength)
            .Select(i => (float)Math.Pow(Math.Sin(Math.PI * i / (FrameLength + 1)), 2)).ToArray();

        /// <summary>Spectral peaks by band (0: 250–520 Hz, 1: 520–1450, 2: 1450–3500, 3: 3500–5500).</summary>
        static SortedDictionary<int, List<Peak>> Peaks(short[] pcm)
        {
            var samples = new short[FrameLength];
            var power = new float[History][];
            var spread = new float[History][];
            for (var i = 0; i < History; i++) { power[i] = new float[Bins]; spread[i] = new float[Bins]; }
            var count = 0;
            int Slot(int lag) => (count + History - 1 - lag) % History;
            var peaks = new SortedDictionary<int, List<Peak>>();
            var fft = new Complex[FrameLength];

            for (var start = 0; start + Hop <= pcm.Length; start += Hop)
            {
                Array.Copy(samples, Hop, samples, 0, FrameLength - Hop);
                Array.Copy(pcm, start, samples, FrameLength - Hop, Hop);

                for (var i = 0; i < FrameLength; i++) fft[i] = new Complex(samples[i] * Window[i], 0);
                Fft(fft);
                var p = new float[Bins];
                for (var b = 0; b < Bins; b++)
                {
                    var c = fft[b];
                    p[b] = (float)Math.Max((c.Real * c.Real + c.Imaginary * c.Imaginary) / 131072.0, 1e-10);
                }
                var s = (float[])p.Clone();
                for (var b = 0; b < Bins - 2; b++) s[b] = Math.Max(p[b], Math.Max(p[b + 1], p[b + 2]));

                count++;
                // carry the new frame's spread back into frames 1, 3 and 6 hops ago (each one also into the next)
                for (var b = 0; b < Bins; b++)
                {
                    var max = s[b];
                    foreach (var lag in SpreadBack)
                    {
                        var earlier = spread[Slot(lag)];
                        earlier[b] = Math.Max(earlier[b], max);
                        max = earlier[b];
                    }
                }
                power[Slot(0)] = p;
                spread[Slot(0)] = s;

                if (count > PeakLag) PickPeaks(count, Slot, power, spread, peaks);
            }
            return peaks;
        }

        static void PickPeaks(int count, Func<int, int> slot, float[][] power, float[][] spread, SortedDictionary<int, List<Peak>> peaks)
        {
            var frame = (uint)(count - 1 - PeakLag);
            var candidate = power[slot(PeakLag)];
            var reference = spread[slot(ReferenceLag)];
            var neighbours = TimeNeighbours.SelectMany(d => new[] { ReferenceLag - d, ReferenceLag + d }).Select(l => spread[slot(l)]).ToArray();

            for (var bin = 10; bin <= 1014; bin++)
            {
                var pw = candidate[bin];
                var below = bin - 1;
                if (pw < MinPeakPower || pw < reference[below]) continue;
                var ok = true;
                foreach (var d in FrequencyNeighbours) if (!(pw > reference[below - d] && pw > reference[below + d])) { ok = false; break; }
                if (!ok) continue;
                foreach (var f in neighbours) if (!(pw > f[below])) { ok = false; break; }
                if (!ok) continue;

                var magnitude = LogMagnitude(pw);
                var curvature = magnitude * 2 - LogMagnitude(candidate[bin - 1]) - LogMagnitude(candidate[bin + 1]);
                if (curvature <= 0) continue;
                var offset = (LogMagnitude(candidate[bin + 1]) - LogMagnitude(candidate[bin - 1])) * 32 / curvature;
                var refined = (ushort)(bin * 64 + offset); // in 1/64 of a bin
                var hz = refined * 125 / 1024;
                int band = hz switch { >= 250 and < 520 => 0, >= 520 and < 1450 => 1, >= 1450 and < 3500 => 2, >= 3500 and <= 5500 => 3, _ => -1 };
                if (band < 0) continue;
                if (!peaks.TryGetValue(band, out var list)) peaks[band] = list = [];
                list.Add(new Peak(frame, (ushort)magnitude, refined));
            }
        }

        static float LogMagnitude(float power) => (float)(Math.Log(Math.Max(power, 1.0 / 64)) * 1477.3 + 6144);

        static byte[] Encode(SortedDictionary<int, List<Peak>> peaks, uint sampleCount)
        {
            var body = new List<byte>();
            foreach (var (band, list) in peaks)
            {
                var enc = new List<byte>();
                uint previous = 0;
                foreach (var pk in list)
                {
                    var delta = pk.Frame - previous;
                    if (delta >= 255) { enc.Add(0xFF); enc.AddRange(BitConverter.GetBytes(pk.Frame)); delta = 0; }
                    enc.Add((byte)delta);
                    enc.AddRange(BitConverter.GetBytes(pk.Magnitude));
                    enc.AddRange(BitConverter.GetBytes(pk.RefinedBin));
                    previous = pk.Frame;
                }
                body.AddRange(BitConverter.GetBytes(0x60030040u + (uint)band));
                body.AddRange(BitConverter.GetBytes((uint)enc.Count));
                body.AddRange(enc);
                while (body.Count % 4 != 0) body.Add(0);
            }
            var bodyLength = (uint)(body.Count + 8);
            uint[] words =
            [
                0xCAFE2580, 0, bodyLength, 0x94119C00, 0, 0, 0, 3u << 27, 0, 0,
                sampleCount + Rate * 24 / 100, 0x007C0000, 0x40000000, bodyLength,
            ];
            var sig = new List<byte>(words.Length * 4 + body.Count);
            foreach (var w in words) sig.AddRange(BitConverter.GetBytes(w));
            sig.AddRange(body);
            var bytes = sig.ToArray();
            var crc = Crc32(bytes.AsSpan(8));
            BitConverter.GetBytes(crc).CopyTo(bytes, 4);
            return bytes;
        }

        static uint Crc32(ReadOnlySpan<byte> data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return ~crc;
        }

        /// <summary>In-place radix-2 FFT (length a power of two).</summary>
        static void Fft(Complex[] a)
        {
            var n = a.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                var bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) (a[i], a[j]) = (a[j], a[i]);
            }
            for (var len = 2; len <= n; len <<= 1)
            {
                var ang = -2 * Math.PI / len;
                var wl = new Complex(Math.Cos(ang), Math.Sin(ang));
                for (var i = 0; i < n; i += len)
                {
                    var w = Complex.One;
                    for (var k = 0; k < len / 2; k++)
                    {
                        var u = a[i + k];
                        var v = a[i + k + len / 2] * w;
                        a[i + k] = u + v;
                        a[i + k + len / 2] = u - v;
                        w *= wl;
                    }
                }
            }
        }
    }
}
