using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Flow.Services;

/// <summary>Three lively colours from a cover: top, middle, and a darkened bottom (for gradients).</summary>
internal static class Palette
{
    const int N = 24;

    public static async Task<(string[] Palette, byte[]? Small)> DecodeAsync(byte[] image, CancellationToken ct)
    {
        try
        {
            using var mem = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(mem.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(image);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            var decoder = await BitmapDecoder.CreateAsync(mem);
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore,
                new BitmapTransform { ScaledWidth = N, ScaledHeight = N, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var px = data.DetachPixelData();

            var top = Pick(px, 0, 9);
            var mid = Pick(px, 8, 16);
            var bottom = Pick(px, 15, 24);
            string[] colors = [Hex(top), Hex(mid), Hex((bottom.R * .55, bottom.G * .55, bottom.B * .55))];
            ct.ThrowIfCancellationRequested();
            try { return (colors, await CompactAsync(decoder)); }
            catch (Exception ex)
            {
                Log.Trace($"compact cover failed: {ex.Message}");
                return (colors, null);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Write($"palette failed: {ex.Message}");
            return (NowPlaying.DefaultPalette, null);
        }
    }

    static async Task<byte[]?> CompactAsync(BitmapDecoder decoder)
    {
        var longest = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        if (longest <= 256) return null;
        uint Scale(uint n) => (uint)Math.Max(1, Math.Round(n * 256d / longest));
        var w = Scale(decoder.PixelWidth);
        var h = Scale(decoder.PixelHeight);
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, w, h, 96, 96, pixels.DetachPixelData());
        await encoder.FlushAsync();
        using var reader = new DataReader(output.GetInputStreamAt(0));
        var bytes = new byte[output.Size];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    static (double R, double G, double B) Pick(byte[] px, int row0, int row1)
    {
        var list = new List<(double Score, double R, double G, double B)>();
        var all = new List<(double Score, double R, double G, double B)>();
        for (var y = 0; y < N; y++)
            for (var x = 0; x < N; x++)
            {
                var i = (y * N + x) * 4;
                double r = px[i], g = px[i + 1], b = px[i + 2];
                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                var l = (max + min) / 510;
                var s = max == min ? 0 : (max - min) / (255 - Math.Abs(max + min - 255));
                var item = (s * (1 - Math.Abs(l - .5)), r, g, b);
                all.Add(item);
                if (y >= row0 && y < row1 && l > .12 && l < .9) list.Add(item);
            }
        if (list.Count == 0) list = all;
        var best = list.OrderByDescending(p => p.Score).Take(Math.Max(1, list.Count / 4)).ToList();
        return (best.Average(p => p.R), best.Average(p => p.G), best.Average(p => p.B));
    }

    static string Hex((double R, double G, double B) c) =>
        $"#{(int)Math.Round(c.R):X2}{(int)Math.Round(c.G):X2}{(int)Math.Round(c.B):X2}";
}
