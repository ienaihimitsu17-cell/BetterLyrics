using System.Security.Cryptography;
using Windows.Storage.Streams;

namespace Flow.Services;

// Full and compact images share one lifetime. No separate recording -> file map
// can outlive a file, and Windows and Pear can share identical image bytes.
internal sealed record Artwork(string Name, string[] Palette, bool Resized, string? Source)
{
    public string Full => $"https://flow.art/{Name}.img";
    public string Small => Resized ? $"https://flow.art/{Name}.png" : Full;

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 8_000_000 };
    static readonly SemaphoreSlim Download = new(1), Reads = new(2), Store = new(1);
    static readonly List<Artwork> Recent = [];
    static string PathFor(string name) => Path.Combine(MediaService.ArtFolder, name);

    public static async Task<Artwork?> ThumbnailAsync(IRandomAccessStreamReference thumb, CancellationToken ct)
    {
        byte[] bytes;
        // A slow WinRT provider must not serialize the next skip behind its open.
        await Reads.WaitAsync(ct);
        try
        {
            using var stream = await thumb.OpenReadAsync();
            ct.ThrowIfCancellationRequested();
            if (stream.Size is 0 or > 8_000_000) return null;
            bytes = new byte[stream.Size];
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)bytes.Length);
            ct.ThrowIfCancellationRequested();
            reader.ReadBytes(bytes);
        }
        finally { Reads.Release(); }
        return await SaveAsync(bytes, null, ct);
    }

    public static async Task<Artwork?> SharpAsync(string url, CancellationToken ct)
    {
        await Download.WaitAsync(ct);
        try
        {
            await Store.WaitAsync(ct);
            try { if (Find(a => a.Source == url) is { } hit) return hit; }
            finally { Store.Release(); }
            var bytes = await Http.GetByteArrayAsync(url, ct);
            return bytes.Length < 2000 ? null : await SaveAsync(bytes, url, ct);
        }
        finally { Download.Release(); }
    }

    static Artwork? Find(Predicate<Artwork> match)
    {
        var hit = Recent.Find(match);
        if (hit == null) return null;
        Recent.Remove(hit);
        if (!File.Exists(PathFor(hit.Name + ".img")) || hit.Resized && !File.Exists(PathFor(hit.Name + ".png"))) return null;
        Recent.Add(hit);
        return hit;
    }

    static async Task<Artwork> SaveAsync(byte[] bytes, string? url, CancellationToken ct)
    {
        await Store.WaitAsync(ct);
        try
        {
            var name = Convert.ToHexString(SHA256.HashData(bytes))[..32];
            if (Find(a => a.Name == name) is { } hit)
            {
                if (url != null) Recent[^1] = hit with { Source = url };
                return Recent[^1];
            }

            var (palette, small) = await Flow.Services.Palette.DecodeAsync(bytes, ct);
            ct.ThrowIfCancellationRequested();
            // Finish a started pair even if the track changes. Only publish complete files.
            await File.WriteAllBytesAsync(PathFor(name + ".img"), bytes);
            if (small != null) await File.WriteAllBytesAsync(PathFor(name + ".png"), small);
            var entry = new Artwork(name, palette, small != null, url);
            Recent.Add(entry);
            if (Recent.Count == 1) CleanPreviousSession(name);
            if (Recent.Count > 30)
            {
                var old = Recent[0];
                Recent.RemoveAt(0);
                Delete(PathFor(old.Name + ".img"));
                if (old.Resized) Delete(PathFor(old.Name + ".png"));
            }
            return entry;
        }
        finally { Store.Release(); }
    }

    static void CleanPreviousSession(string keep)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(MediaService.ArtFolder))
            {
                var key = Path.GetFileNameWithoutExtension(path);
                var managed = key.Length is 16 or 32 && key.All(Uri.IsHexDigit) && Path.GetExtension(path) is ".png" or ".img";
                var legacy = key.StartsWith("hi-") && Guid.TryParseExact(key[3..], "N", out _) && path.EndsWith(".jpg");
                if (key != keep && (managed || legacy)) Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
