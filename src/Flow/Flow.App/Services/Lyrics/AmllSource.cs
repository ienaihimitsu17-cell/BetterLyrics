using Lyricify.Lyrics.Parsers;

namespace Flow.Services.Lyrics;

/// <summary>Hand-timed TTML from AMLL. A stale index can still answer while its replacement downloads.</summary>
internal sealed class AmllSource : ILyricsSource
{
    const string Base = "https://raw.githubusercontent.com/amll-dev/amll-ttml-db/refs/heads/main";
    const int MinimumEntries = 1000; // the database already has over 3,000 songs
    static readonly TimeSpan FreshFor = TimeSpan.FromDays(2);
    static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    readonly SemaphoreSlim _gate = new(1, 1);
    AmllIndex? _index;
    Task? _refresh;
    DateTime _checkAfter;
    public LyricsSource Id => LyricsSource.Amll;

    static string IndexPath => Path.Combine(FlowPaths.Root, "amll-index.jsonl");

    static AmllIndex ReadIndex(string path, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var index = AmllIndex.Load(path, ct);
        Log.Trace($"AMLL: read {index.Count} entries in {started.ElapsedMilliseconds}ms");
        return index;
    }

    async Task<AmllIndex?> IndexAsync(CancellationToken ct)
    {
        Task load;
        await _gate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow < _checkAfter) return _index;
            if (_index == null && _refresh == null && File.Exists(IndexPath))
            {
                try
                {
                    var cached = ReadIndex(IndexPath, ct);
                    if (cached.Count >= MinimumEntries)
                    {
                        _index = cached;
                        _checkAfter = File.GetLastWriteTimeUtc(IndexPath) + FreshFor;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Write($"AMLL index read failed: {ex.Message}");
                }
            }
            if (DateTime.UtcNow < _checkAfter) return _index;
            if (_refresh is not { IsCompleted: false })
                _refresh = RefreshAsync(Math.Max(MinimumEntries, (_index?.Count ?? 0) * 9 / 10));
            if (_index != null) return _index;
            load = _refresh;
        }
        finally { _gate.Release(); }

        // Even the first download belongs to the database. A skip cancels only this waiter.
        await load.WaitAsync(ct);
        return _index;
    }

    async Task RefreshAsync(int minimum)
    {
        var updated = await DownloadAsync(minimum);
        await _gate.WaitAsync();
        try
        {
            if (updated != null) _index = updated;
            _checkAfter = DateTime.UtcNow + (updated == null ? RetryAfter : FreshFor);
        }
        finally { _gate.Release(); }
    }

    async Task<AmllIndex?> DownloadAsync(int minimum)
    {
        var tmp = IndexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            using var response = await _http.GetAsync($"{Base}/metadata/raw-lyrics-index.jsonl", HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using (var file = File.Create(tmp))
                await response.Content.CopyToAsync(file, token);
            var index = ReadIndex(tmp, token);
            if (index.Count < minimum) throw new InvalidDataException($"only {index.Count} valid entries");
            token.ThrowIfCancellationRequested();
            File.Move(tmp, IndexPath, overwrite: true);
            return index;
        }
        catch (Exception ex)
        {
            Log.Write($"AMLL index download failed: {ex.Message}");
            return null;
        }
        finally { try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    public Task<List<LyricsResult>> SearchAsync(SongQuery q, int max, CancellationToken ct) => Task.Run(async () =>
    {
        var list = new List<LyricsResult>();
        var index = await IndexAsync(ct);
        if (index == null) return list;
        foreach (var (e, _) in index.Find(q.Title, q.Artist, max, ct))
        {
            ct.ThrowIfCancellationRequested();
            var ttml = await _http.GetStringAsync($"{Base}/raw-lyrics/{e.File}", ct);
            ct.ThrowIfCancellationRequested();
            var lines = LyricsConvert.FromData(TtmlParser.Parse(ttml), q.DurationMs, timedEnds: true);
            if (lines.Count == 0) continue;
            var r = LyricsConvert.Make(q, Id, e.File, e.Title, e.Artist, null, lines, e.Album);
            // Preserve the final score based on the primary title and joined artists, not the best alias.
            list.Add(r with { Score = LyricsConvert.TitleScore(q.Title, e.Title) * .6 + LyricsConvert.ArtistScore(q.Artist, e.Artist) * .4 });
        }
        return list;
    }, ct);
}
