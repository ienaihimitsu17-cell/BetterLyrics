using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Flow.Services.Lyrics;

/// <summary>
/// Shows a confident timed match while slower sources finish. Ranks by recording fit,
/// timing, language and source preferences. Manual choices always win.
/// </summary>
internal sealed partial class LyricsService
{
    readonly Dictionary<LyricsSource, ILyricsSource> _sources;
    readonly Dictionary<string, List<LyricsResult>> _candidates = [];
    readonly Dictionary<string, int> _cacheEpoch = [];
    readonly HashSet<string> _koreanArtists = new(StringComparer.OrdinalIgnoreCase);
    int _cleared, _candidateRequest;
    Prefs _prefs;
    Timer? _offsetSave;

    /// <summary>Per-song choices the user made in "가사 고치기".</summary>
    sealed class Prefs
    {
        public Dictionary<string, double> Offsets { get; set; } = [];
        public Dictionary<string, string> Picks { get; set; } = []; // key → "Source|CandidateId" or "none"
    }

    static string PrefsPath => Path.Combine(FlowPaths.Root, "lyrics-prefs.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public LyricsService()
    {
        var netease = new NeteaseSource();
        _sources = new()
        {
            [LyricsSource.LrcLib] = new LrcLibSource(),
            [LyricsSource.QQ] = new QQSource(),
            [LyricsSource.Netease] = netease,
            [LyricsSource.Kugou] = new KugouSource(),
            [LyricsSource.Amll] = new AmllSource(),
            [LyricsSource.Local] = new LocalSource(),
            [LyricsSource.YouTubeMusic] = new YouTubeMusicSource(),
        };
        try { _prefs = File.Exists(PrefsPath) ? JsonSerializer.Deserialize<Prefs>(File.ReadAllText(PrefsPath)) ?? new() : new(); }
        catch (Exception) { _prefs = new(); }
    }

    void SavePrefs()
    {
        _offsetSave?.Dispose();
        _offsetSave = null;
        try { FlowPaths.WriteAtomic(PrefsPath, JsonSerializer.Serialize(_prefs, Json)); }
        catch (Exception ex) { Log.Write($"lyrics prefs save failed: {ex.Message}"); }
    }

    public double OffsetFor(string key) => _prefs.Offsets.TryGetValue(key, out var v) ? v : 0;

    public double ChangeOffset(string key, double deltaMs)
    {
        var v = Math.Round((OffsetFor(key) + deltaMs) / 100) * 100;
        if (Math.Abs(v) < 1) _prefs.Offsets.Remove(key); else _prefs.Offsets[key] = v;
        // Wait beyond the timing button's first repeat (470 ms) so a hold produces one write.
        _offsetSave ??= new Timer(_ => UiThread.Run(FlushOffsets));
        _offsetSave.Change(600, Timeout.Infinite);
        return v;
    }

    public void FlushOffsets()
    {
        if (_offsetSave != null) SavePrefs();
    }

    public static SongQuery Query(NowPlaying s)
    {
        var clean = LyricsConvert.CleanTitle(s.Title);
        return new SongQuery(s.Key, s.Title, clean, s.Artist, LyricsConvert.MainArtist(s.Artist), s.Album, s.DurationMs, s.VideoId);
    }

    // ---------------------------------------------------------------- automatic search

    // One set of source requests survives Pear resolving the video id a moment after
    // Windows reports the title. A speculative set is never published under a guessed disk key.
    internal sealed class Search(bool speculative = false)
    {
        public bool Speculative => speculative;
        public bool Fresh { get; init; }
        public bool MusicVideo { get; set; }
        readonly CancellationTokenSource _stop = new();
        readonly Dictionary<LyricsSource, Task<List<LyricsResult>>> _jobs = [];

        const int Limit = 3;
        readonly Dictionary<LyricsSource, TaskCompletionSource<List<LyricsResult>>[]> _early = [];

        public Task<List<LyricsResult>>[] Results(ILyricsSource source, SongQuery q)
        {
            lock (_jobs)
            {
                var batch = Start(source, q);
                return _early.TryGetValue(source.Id, out var hits) ? [.. hits.Select(h => h.Task), batch] : [batch];
            }
        }

        public void RetryMisses()
        {
            lock (_jobs)
            {
                // Don't repeat a whole set of empty lookups when we already have a strong match.
                if (_jobs.Values.Any(job => job.IsCompletedSuccessfully &&
                    job.Result.Any(r => r.Synced && r.Score >= .88))) return;
                foreach (var (id, job) in _jobs)
                    if (job.IsCompletedSuccessfully && job.Result.Count == 0) _jobs.Remove(id);
            }
        }

        public void Cancel() => _stop.Cancel();

        public Task<List<LyricsResult>> Start(ILyricsSource source, SongQuery q)
        {
            lock (_jobs)
            {
                if (_jobs.TryGetValue(source.Id, out var job)) return job;
                // Keep every completed cut available even if another download
                // stalls. A metadata-perfect KRC can be in a different language.
                TaskCompletionSource<List<LyricsResult>>[] early = [];
                if (source.Id is LyricsSource.Kugou or LyricsSource.QQ or LyricsSource.Netease)
                {
                    early = _early[source.Id] = Enumerable.Range(0, Limit)
                        .Select(_ => new TaskCompletionSource<List<LyricsResult>>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
                    int next = -1;
                    q = q with { CandidateReady = hit =>
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i < early.Length) early[i].TrySetResult([hit]);
                    } };
                }
                return _jobs[source.Id] = Task.Run(async () =>
                {
                    try { return await FetchAsync(source, q, _stop.Token); }
                    finally { foreach (var hit in early) hit.TrySetResult([]); }
                });
            }
        }

        static async Task<List<LyricsResult>> FetchAsync(ILyricsSource source, SongQuery q, CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                return await source.SearchAsync(q with { Automatic = true }, Limit, timeout.Token).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) { if (!ct.IsCancellationRequested) Log.Write($"lyrics: {source.Id} timed out"); }
            catch (Exception ex) { Log.Write($"lyrics: {source.Id} failed: {ex.Message}"); }
            return [];
        }
    }

    (NowPlaying Song, Search Jobs)? _next;

    public void ForgetNext()
    {
        _next?.Jobs.Cancel();
        _next = null;
    }

    public void Prefetch(NowPlaying song)
    {
        if (!FlowSettings.Current.LyricsCache || string.IsNullOrEmpty(song.VideoId) ||
            string.IsNullOrWhiteSpace(song.Title) || string.IsNullOrWhiteSpace(song.Artist) ||
            _prefs.Picks.ContainsKey(song.Key) || _next?.Song.VideoId == song.VideoId) return;
        ForgetNext();
        var jobs = new Search(speculative: true);
        _next = (song, jobs);
        var q = Query(song);
        foreach (var src in EnabledSources())
            if (src != LyricsSource.Local) _ = jobs.Start(_sources[src], q);
    }

    public Search Begin(NowPlaying song, Search? previous)
    {
        if (previous is { Fresh: true }) return previous;
        if (song.VideoId != null && _next is { } next)
        {
            _next = null;
            if (next.Song.VideoId != song.VideoId || !FlowSettings.Current.LyricsCache)
            {
                next.Jobs.Cancel();
                return previous ?? new Search();
            }
            previous?.Cancel();
            next.Jobs.RetryMisses();
            return next.Jobs;
        }
        return previous ?? new Search();
    }

    public Task<LyricsState> GetAsync(NowPlaying song, CancellationToken ct, Search? search = null, Action<LyricsState>? preview = null)
    {
        if (string.IsNullOrWhiteSpace(song.Title)) return Task.FromResult(LyricsState.None(song.Key));
        var pick = _prefs.Picks.GetValueOrDefault(song.Key);
        if (pick == "none") return Task.FromResult(LyricsState.Hidden(song.Key));
        var order = EnabledSources().ToArray();
        int epoch;
        lock (_cacheEpoch) epoch = _cacheEpoch.GetValueOrDefault(song.Key, _cleared);
        // A predicted title alone isn't proof of the recording. Give only that case
        // a short grace period to claim the warm results before duplicating requests.
        var predicted = song.VideoId == null && _next?.Song.Key == song.Key;
        return Task.Run(async () =>
        {
            var jobs = search ?? new Search();
            using var registration = search == null ? ct.Register(jobs.Cancel) : default;
            var q = Query(song);
            if (pick != null && await FromPickAsync(q, pick, ct) is { } picked) return new LyricsState(q.Key, picked, "ok");
            if (!jobs.Fresh && FlowSettings.Current.LyricsCache && ReadCache(song.RecordingKey) is { } cached &&
                cached.Key == q.Key && order.Contains(cached.Source) && cached.CacheOrder == string.Join(",", order) &&
                !IsRomanized(cached, q) && AutoFit(cached, q) &&
                cached.CacheVersion == 2)
                return new LyricsState(q.Key, cached, "ok");
            if (predicted) await Task.Delay(200, ct);
            return await FindAsync(q, song.RecordingKey, jobs, order, epoch, preview, ct);
        }, ct);
    }

    sealed record Candidate(LyricsResult Song, VocalText Text, string? Version, double Rank, bool Fast);

    async Task<LyricsState> FindAsync(SongQuery q, string recording, Search jobs, LyricsSource[] order, int epoch,
        Action<LyricsState>? preview, CancellationToken ct)
    {
        var pending = order.Where(src => src != LyricsSource.YouTubeMusic || !string.IsNullOrEmpty(q.VideoId))
            .SelectMany(src => jobs.Results(_sources[src], q)).ToList();
        var version = VersionOf(q.Title, q.Album);
        var metadata = q.Title + " " + q.Artist + " " + q.Album;
        var hanTitle = q.Title.Any(c => c is >= '\u3400' and <= '\u9fff');
        bool knownKorean;
        lock (_koreanArtists) knownKorean = _koreanArtists.Contains(q.MainArtist);
        var candidates = new List<Candidate>();
        var received = new HashSet<LyricsResult>(ReferenceEqualityComparer.Instance);
        Candidate? reference = null;
        LyricsResult? shown = null;
        while (pending.Count > 0)
        {
            await Task.WhenAny(pending).WaitAsync(ct);
            // Drain completed batches together so a warm cache produces a single update.
            var added = false;
            foreach (var task in pending.Where(t => t.IsCompleted).ToArray())
            {
                pending.Remove(task);
                foreach (var candidate in await task)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!received.Add(candidate)) continue; // individual download and completed batch
                    var own = candidate.Source == LyricsSource.YouTubeMusic;
                    var r = jobs.Speculative || (q.VideoId != null && candidate.Source is not (LyricsSource.Local or LyricsSource.Amll))
                        ? ForRecording(candidate, q) : candidate;
                    if (!own && (r.Score < .62 || IsRomanized(r, q))) continue;
                    var fit = Fit(r, q);
                    var fast = r.Synced && r.Score >= .88 && (fit == "맞음" || (fit == "모름" && r.Score >= .9));
                    var entry = new Candidate(r, new VocalText(r), VersionOf(r.Title, r.Album),
                        Rank(r, q, Array.IndexOf(order, r.Source)), fast);
                    if (own && !entry.Text.Empty)
                    {
                        reference = entry;
                        // Weak evidence for future Latin-script titles without their own lyrics.
                        if (entry.Text.Korean && q.MainArtist.Length > 0)
                            lock (_koreanArtists) _koreanArtists.Add(q.MainArtist);
                    }
                    candidates.Add(entry);
                    added = true;
                }
            }
            var final = pending.Count == 0;
            if (!added && !final) continue;

            // A late recording-specific text supersedes provisional metadata, even
            // when it has no timestamps. Reconsider *all* cuts, not just each
            // provider's fastest or highest-ranked version.
            bool korean = knownKorean || version == "ko" || HasHangul(metadata) ||
                candidates.Any(c => c.Text.Korean && c.Song.Score >= .9 && AutoFit(c.Song, q));
            int textRejected = 0, versionRejected = 0;
            var choices = new Dictionary<LyricsSource, (LyricsResult Song, double Rank)>();
            var alternates = new Dictionary<LyricsSource, LyricsResult>();
            foreach (var c in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var r = c.Song;
                var score = c.Rank;
                if (reference != null && c != reference)
                {
                    if (!r.Synced) continue;
                    var similarity = reference.Text.Similarity(c.Text);
                    if (similarity < .45) { textRejected++; continue; }
                    score += 12 * similarity;
                }
                else if (reference == null)
                {
                    if (c.Version != null && c.Version != version) { versionRejected++; continue; }
                    if (c.Text.Chinese && !hanTitle && version != "zh")
                    {
                        // A Latin title says little about the artist. Avoid
                        // guessing their nationality from a hard-coded list.
                        if (korean) score -= 120;
                        if (!final) continue;
                    }
                }
                if (!AutoFit(r, q))
                {
                    if (jobs.MusicVideo && r.Synced && r.Score >= .8 &&
                        (!alternates.TryGetValue(r.Source, out var alt) || r.Score > alt.Score))
                        alternates[r.Source] = r;
                    continue;
                }
                if (!final && !c.Fast && reference == null && shown != r) continue;
                if (!choices.TryGetValue(r.Source, out var old) || score > old.Rank)
                    choices[r.Source] = (r, score);
            }
            if (choices.Count == 0)
            {
                if (final) shown = null;
                continue;
            }
            Dictionary<LyricsSource, LyricTiming> timing = [];
            Dictionary<LyricsSource, string> diagnostics = [];
            if (final)
                timing = LyricsConsensus.Compare(choices.Values.Select(v => v.Song).Concat(alternates.Values), jobs.MusicVideo, ct, diagnostics);

            double Value((LyricsResult Song, double Rank) v) =>
                v.Rank - (timing.GetValueOrDefault(v.Song.Source)?.Penalty ?? 0);
            var winner = choices.Values.MaxBy(Value);
            var choice = winner.Song;
            if (shown != null && (shown.Synced || !choice.Synced) && choices.TryGetValue(shown.Source, out var current) && current.Song == shown &&
                !(timing.GetValueOrDefault(shown.Source)?.Penalty > 0) &&
                (choice.Score < .88 || (Value(winner) < Value(current) + 8 && !(choice.WordSynced && !shown.WordSynced))))
                choice = shown;
            var changed = shown != choice;
            shown = choice;
            if (timing.TryGetValue(choice.Source, out var plan)) shown = choice with { Timing = plan };
            if (final)
            {
                var basis = reference == null ? "none" : reference.Song.Synced ? "timed" : "plain";
                var detail = diagnostics.GetValueOrDefault(choice.Source) ??
                    (!choice.Synced ? "consensus=plain" : choice.Source == LyricsSource.Local ? "consensus=local" : "consensus=ineligible");
                shown = shown with { MatchInfo = $"reference={basis} candidates={candidates.Count} " +
                    $"textRejected={textRejected} versionRejected={versionRejected} {detail}" };
            }
            if (changed) preview?.Invoke(new LyricsState(q.Key, shown, "ok"));
        }
        ct.ThrowIfCancellationRequested();
        if (shown == null) return LyricsState.None(q.Key);
        // Don't turn a temporary YouTube Music miss into a permanent language guess.
        bool uncertain = reference == null && !hanTitle && version != "zh" && q.VideoId != null &&
            order.Contains(LyricsSource.YouTubeMusic) && candidates.Any(c => c.Song.Source == shown.Source &&
                c.Song.CandidateId == shown.CandidateId && c.Text.Chinese);
        if (FlowSettings.Current.LyricsCache && !uncertain)
            WriteCache(shown with { CacheOrder = string.Join(",", order), CacheVersion = 2 }, recording, epoch, ct);
        return new LyricsState(q.Key, shown, "ok");
    }

    // Queue metadata often lacks the full artist list and exact duration. The video id has
    // been verified by now, but all name-based matches must still pass the real song's filters.
    static LyricsResult ForRecording(LyricsResult r, SongQuery q)
    {
        if (r.Source == LyricsSource.YouTubeMusic)
            r = r with { Title = q.Title, Artist = q.Artist, DurationMs = q.DurationMs > 0 ? q.DurationMs : null };
        var score = r.Source switch
        {
            LyricsSource.Local => r.Score,
            LyricsSource.Amll => LyricsConvert.TitleScore(q.Title, r.Title) * .6 + LyricsConvert.ArtistScore(q.Artist, r.Artist) * .4,
            _ => LyricsConvert.Score(q, r.Title, r.Artist, r.DurationMs),
        };
        return r with { Key = q.Key, Score = score };
    }

    /// <summary>How well a lyrics version fits the song that is playing (bigger is better).</summary>
    internal static double Rank(LyricsResult r, SongQuery q, int sourceIndex)
    {
        var rank = r.Score * 30 - sourceIndex * 2;
        if (r.Synced) rank += 100;
        if (r.WordSynced) rank += 10;
        if (r.Source == LyricsSource.Local) rank += 60; // the user's own lyric files come first
        if (r.Source == LyricsSource.YouTubeMusic) rank += 45; // the playing recording's own lyrics, no guessing by name
        rank += Fit(r, q) switch { "맞음" => 40, "모름" => 14, "조금 다름" => 6, _ => -35 };
        rank += ScriptBonus(r, q);
        return rank;
    }

    /// <summary>Does the lyrics' length fit the song? Compares durations, and where lines end.</summary>
    internal static string Fit(LyricsResult r, SongQuery q)
    {
        if (q.DurationMs <= 0) return "모름";
        if (r.Synced && r.Lines.Count > 0)
        {
            var lastStart = r.Lines.Max(l => l.T);
            if (lastStart > q.DurationMs + 3000) return "다름"; // lines after the song has ended: another cut
        }
        if (r.DurationMs is not > 0) return "모름";
        var d = Math.Abs(r.DurationMs.Value - q.DurationMs);
        return d <= 1500 ? "맞음" : d <= 4000 ? "조금 다름" : "다름";
    }

    // A length mismatch is still available in the manual picker. A local
    // file belongs to the user, so never discard it for its reported length.
    internal static bool AutoFit(LyricsResult r, SongQuery q) =>
        r.Source == LyricsSource.Local || Fit(r, q) != "다름";

    public bool HasSources => EnabledSources().Any();

    IEnumerable<LyricsSource> EnabledSources()
    {
        var s = FlowSettings.Current;
        return s.LyricsOrder.Where(x => s.LyricsEnabled.Contains(x) && _sources.ContainsKey(x));
    }

    // ---------------------------------------------------------------- "가사 고치기": all candidates, pick one

    /// <summary>Asks every enabled source at once for this song, best matches first.</summary>
    public async Task<List<LyricsResult>> CandidatesAsync(NowPlaying song, CancellationToken ct)
    {
        var order = EnabledSources().ToArray();
        var request = ++_candidateRequest;
        var all = await Task.Run(() => CandidatesAsync(Query(song), order, ct), ct);
        ct.ThrowIfCancellationRequested();
        if (request != _candidateRequest) throw new OperationCanceledException();
        _candidates.Clear();
        _candidates[song.RecordingKey] = all;
        return all;
    }

    async Task<List<LyricsResult>> CandidatesAsync(SongQuery q, LyricsSource[] order, CancellationToken ct)
    {
        var tasks = order.Select(async src =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                return await _sources[src].SearchAsync(q, 3, timeout.Token).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Log.Write($"lyrics candidates: {src} failed: {ex.Message}"); return []; }
        });
        return (await Task.WhenAll(tasks)).SelectMany(x => x)
            .Where(r => r.Score >= .45)
            .OrderByDescending(r => r.Score >= .62).ThenByDescending(r => r.Synced).ThenByDescending(r => r.WordSynced).ThenByDescending(r => r.Score)
            .ToList();
    }

    public LyricsState Pick(NowPlaying song, string source, string candidateId)
    {
        var key = song.Key;
        if (source == "none")
        {
            _prefs.Picks[key] = "none";
            SavePrefs();
            return LyricsState.Hidden(key);
        }
        var chosen = _candidates.TryGetValue(song.RecordingKey, out var list) ? list.FirstOrDefault(r => r.Source.ToString() == source && r.CandidateId == candidateId) : null;
        if (chosen == null) return LyricsState.None(key);
        try { FlowPaths.WriteAtomic(PickFile(key), JsonSerializer.Serialize(chosen, Json)); }
        catch (Exception ex)
        {
            Log.Write($"lyrics pick save failed: {ex.Message}");
            return LyricsState.None(key);
        }
        _prefs.Picks[key] = $"{source}|{candidateId}";
        SavePrefs();
        return new LyricsState(key, chosen, "ok");
    }

    /// <summary>Forget a hand pick or "no lyrics" for this song and search again.</summary>
    public void ClearPick(NowPlaying song)
    {
        var key = song.Key;
        if (_sources.GetValueOrDefault(LyricsSource.Local) is LocalSource local) local.Invalidate();
        if (_prefs.Picks.Remove(key)) SavePrefs();
        lock (_cacheEpoch)
        {
            _cacheEpoch[key] = _cacheEpoch.GetValueOrDefault(key, _cleared) + 1;
            try { File.Delete(CacheFile(song.RecordingKey)); } catch (Exception) { }
        }
    }

    static async Task<LyricsResult?> FromPickAsync(SongQuery q, string pick, CancellationToken ct)
    {
        var path = PickFile(q.Key);
        if (File.Exists(path))
        {
            try
            {
                var r = LyricsConvert.FromDisk(JsonSerializer.Deserialize<LyricsResult>(await File.ReadAllTextAsync(path, ct)));
                if (r?.Key == q.Key && LyricsSourceInfo.DefaultOrder.Contains(r.Source) && $"{r.Source}|{r.CandidateId}" == pick) return r;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        return null;
    }

    // ---------------------------------------------------------------- clean-up of lines

    const string Role = @"(?:作词|作詞|作曲|编曲|編曲|词|詞|曲|编|編|混|制作|製作|制作人|製作人|监制|監製|混音|母带|母帶|和声|和聲|吉他|贝斯|鼓|录音|錄音|出品|发行|發行|统筹|策划|企划|OP|SP|" +
        @"作詩|プロデュース|ミックス|マスタリング|작사|작곡|편곡|프로듀서|프로듀싱|믹싱|마스터링|녹음|" +
        @"Lyricist|Lyrics|Composer|Arranger|Producer|Producing|Production|Mixing|Mastering|Mixed|Mastered|Produced|Written|Composed|Arranged|Music)";
    // A slash can separate roles ("작사/작곡: …") or introduce the names.
    [GeneratedRegex(@"^\s*" + Role + @"(?:\s*[/／&·・、,]\s*" + Role + @")*(?:(?:\s+by)?\s*(?<sep>[:：/／–—-])\s*|\s+by\s+)\S", RegexOptions.IgnoreCase)]
    private static partial Regex Credit();

    static bool IsCredit(LyricsResult r, NowPlaying? song, int i, bool edge)
    {
        var lines = r.Lines;
        var m = Credit().Match(lines[i].Text);
        if (!m.Success) return false;
        // A hyphen inside an English word ("mixed-up") is not a separator.
        var sep = m.Groups["sep"];
        if (sep.Value == "-" && char.IsAsciiLetter(lines[i].Text[sep.Index - 1]) &&
            char.IsAsciiLetter(lines[i].Text[sep.Index + 1])) return false;
        // In a verse require an explicit label. Keep isolated sung words even if
        // their text resembles one ("작곡: …").
        if (lines[i].Words is { Count: > 0 } words)
        {
            // KRC/QRC also time metadata. Require the entire label and name
            // to be timed as well as another metadata row next to it.
            if (!edge || string.Concat(words.Select(w => w.Text)).Trim() != lines[i].Text.Trim()) return false;
            bool Metadata(string text) => Credit().IsMatch(text) || IsTitleLine(text, r, song);
            return (i > 0 && Metadata(lines[i - 1].Text)) ||
                (i + 1 < lines.Count && Metadata(lines[i + 1].Text));
        }
        return sep.Value is ":" or "：" || edge;
    }

    // This path also handles cached results and manual picks. Keep the original
    // timing and romanization separate from the translation policy.
    internal static LyricsResult Clean(LyricsResult r, NowPlaying? song = null)
    {
        var lines = r.Lines;
        if (FlowSettings.Current.LyricsHideCredits)
        {
            // Remove metadata without retiming the vocals or inferring new ends.
            lines = lines.Where((line, i) =>
            {
                var edge = i < 5 || i >= r.Lines.Count - 5;
                if (edge && IsTitleLine(line.Text, r, song)) return false;
                return !IsCredit(r, song, i, edge);
            }).ToList();
        }
        if (r.HasTranslation)
        {
            // Count vocal lines, not letters: a long English hook should not
            // turn a Korean song into one that needs translation.
            int vocal = 0, korean = 0;
            foreach (var line in lines)
            {
                if (!line.Text.Any(char.IsLetter) || Credit().IsMatch(line.Text)) continue;
                vocal++;
                if (LyricsConvert.IsKorean(line.Text)) korean++;
            }
            var koreanSong = vocal > 0 && korean * 2 >= vocal;
            lines = lines.Select(l => l.Tr != null && (koreanSong || LyricsConvert.IsKorean(l.Text) ||
                !LyricsConvert.IsKorean(l.Tr)) ? l with { Tr = null } : l).ToList();
        }
        return ReferenceEquals(lines, r.Lines) ? r : r with { Lines = lines };
    }

    [GeneratedRegex(@"\b(?:feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.IgnoreCase)]
    private static partial Regex Featuring();

    static bool IsTitleLine(string text, LyricsResult r, NowPlaying? song)
    {
        // Try each separator: the title or artist can itself contain a hyphen.
        if (text.Length > 512 || text.Trim().Equals(r.Title, StringComparison.OrdinalIgnoreCase) ||
            text.Trim().Equals(song?.Title, StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = 1; i < text.Length - 1; i++)
        {
            if (text[i] is not ('-' or '–' or '—' or '－' or '|' or '｜')) continue;
            var left = text[..i];
            var right = text[(i + 1)..];
            bool Matches(string t, string a) => (SameName(left, t) && SameName(right, a)) ||
                (SameName(right, t) && SameName(left, a));
            if (Matches(r.Title, r.Artist) || (song != null && (song.Title != r.Title || song.Artist != r.Artist) &&
                Matches(song.Title, song.Artist))) return true;
        }
        return false;
    }

    static bool SameName(string a, string b)
    {
        static IEnumerable<string> Names(string s)
        {
            s = Featuring().Replace(s.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), "").Replace("&", " and ");
            foreach (var part in s.Split(['(', ')', '[', ']', '【', '】', ',', '、'], StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Regex.Replace(part, @"[^\p{L}\p{N}]+", " ").Trim();
                if (name.Length > 0) yield return name;
            }
        }
        foreach (var x in Names(a))
        foreach (var y in Names(b))
        {
            if (x.Replace(" ", "") == y.Replace(" ", "")) return true;
            // Only match whole words and require most of the longer name.
            var (shorter, longer) = x.Length < y.Length ? (x, y) : (y, x);
            if (shorter.Length >= 4 && shorter.Length * 3 >= longer.Length * 2 &&
                (" " + longer + " ").Contains(" " + shorter + " ", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // One romanized Korean word: syllables of (consonant) + vowel + (final), as sites write them
    // ("tteona", "shipeunde", "kkabwah", "marhaejwo").
    static readonly Regex KoreanRoman = new(
        "^(?:(?:kk|tt|pp|ss|jj|ch|sh|[gkndtrlmbpsjhc])?(?:yeo|yae|ye|ya|yo|yu|wae|wa|we|wi|wo|ui|oe|eo|ae|eu|a|e|i|o|u)(?:ng|[kgnlmpbtsh])?)+$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    static readonly Regex JapaneseRoman = new(
        "^(?:(?:kk|tt|pp|ss|tch|ky|gy|sh|ch|ts|ny|hy|my|ry|by|py|[kstnhmyrwgzdbpfj])?[aiueo]|n)+$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    // "ni-ga", "tteona-gal-kkabwah", "ha-go": syllables joined by hyphens, typical of romanized lyrics
    static readonly Regex Hyphenated = new(@"\b[a-z]{1,7}(?:-[a-z]{1,7})+\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    static bool HasHangul(string s) => s.Any(ch => ch is >= '\uAC00' and <= '\uD7A3');
    static bool HasKana(string s) => s.Any(ch => ch is >= '\u3040' and <= '\u30FF');

    /// <summary>
    /// Lyrics of a Korean (or Japanese) song written only in Latin letters (the romanization some sites keep
    /// instead of the real lyrics): "ama keobi nanabwah ni-ga …" for a song titled in Hangul. English parts
    /// (a rap verse, a chorus) don't hide it: only words of 4+ letters count, and English rarely reads as Korean.
    /// </summary>
    internal static bool IsRomanized(LyricsResult r, SongQuery q)
    {
        var who = q.Title + " " + q.Artist;
        var korean = HasHangul(who);
        var japanese = !korean && HasKana(who);
        if (!korean && !japanese) return false;
        return LooksRomanized(r.Lines.Select(l => l.Text), korean);
    }

    static bool LooksRomanized(IEnumerable<string> texts, bool korean)
    {
        int native = 0, latin = 0, words = 0, roman = 0, hyphens = 0;
        var pattern = korean ? KoreanRoman : JapaneseRoman;
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (var ch in text)
            {
                if (korean ? ch is >= '\uAC00' and <= '\uD7A3' : ch is >= '\u3040' and <= '\u30FF' or >= '\u4E00' and <= '\u9FFF') native++;
                else if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z') latin++;
            }
            var lower = text.ToLowerInvariant();
            hyphens += Hyphenated.Matches(lower).Count;
            foreach (var w in Regex.Split(lower, "[^a-z]+"))
            {
                if (w.Length < 4) continue;
                words++;
                if (pattern.IsMatch(w)) roman++;
            }
        }
        if (latin < 40 || native > (native + latin) * .1) return false; // has real Hangul/kana lyrics
        if (korean && hyphens >= 4 && roman >= words * .25) return true;
        return words >= 8 && roman >= words * .4;
    }

    /// <summary>For a Korean or Japanese song: lyrics in its own script come before anything in Latin letters.</summary>
    internal static double ScriptBonus(LyricsResult r, SongQuery q)
    {
        var who = q.Title + " " + q.Artist;
        if (HasHangul(who)) return r.Lines.Any(l => HasHangul(l.Text)) ? 25 : -40;
        if (HasKana(who)) return r.Lines.Any(l => HasKana(l.Text) || l.Text.Any(ch => ch is >= '\u4E00' and <= '\u9FFF')) ? 25 : -40;
        return 0;
    }

    // ---------------------------------------------------------------- disk cache

    public static string CacheFolder => Directory.CreateDirectory(Path.Combine(FlowPaths.Root, "lyrics")).FullName;
    static string Hash(string key) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20];
    static string CacheFile(string key) => Path.Combine(CacheFolder, Hash(key) + ".v5.json"); // v5: recording text and language checked
    static string PickFile(string key) => Path.Combine(CacheFolder, Hash(key) + ".pick.json");

    static LyricsResult? ReadCache(string key)
    {
        try { return File.Exists(CacheFile(key)) ? LyricsConvert.FromDisk(JsonSerializer.Deserialize<LyricsResult>(File.ReadAllText(CacheFile(key)))) : null; }
        catch (Exception) { return null; }
    }

    void WriteCache(LyricsResult r, string recording, int epoch, CancellationToken ct)
    {
        // Keep serialization and file writes off the UI lock. Only publication
        // races "다시 찾기", which must invalidate older searches for this key.
        string? tmp = null;
        try
        {
            var path = CacheFile(recording);
            tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(r, Json));
            lock (_cacheEpoch)
                if (!ct.IsCancellationRequested && epoch == _cacheEpoch.GetValueOrDefault(r.Key, _cleared))
                    File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) { Log.Write($"lyrics cache write failed: {ex.Message}"); }
        finally { if (tmp != null) try { File.Delete(tmp); } catch (Exception) { } }
    }

    public static int CachedCount()
    {
        try { return Directory.EnumerateFiles(CacheFolder, "*.json").Count(f => !f.EndsWith(".pick.json")); }
        catch (Exception) { return 0; }
    }

    public void ClearCache()
    {
        lock (_cacheEpoch)
        {
            _cleared = _cacheEpoch.Values.DefaultIfEmpty(_cleared).Max() + 1;
            _cacheEpoch.Clear();
        }
        try { foreach (var f in Directory.EnumerateFiles(CacheFolder, "*.json")) if (!f.EndsWith(".pick.json")) File.Delete(f); }
        catch (Exception ex) { Log.Write($"cache clear failed: {ex.Message}"); }
    }
}
