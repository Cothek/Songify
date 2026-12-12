using Songify.Core.Audio;
using Songify.Core.Infrastructure;
using Songify.Core.Matching;
using Songify.Core.Models;
using Songify.Core.Spotify;
using Songify.Core.YouTube;

namespace Songify.Core.Processing;

/// <summary>
/// A track waiting for the Spotify recorder, which looks it up in the Spotify app and records it. If Spotify doesn't
/// have it or recording fails, the song comes from YouTube instead.
/// </summary>
public sealed class SpotifyJob
{
    internal SpotifyJob(TrackRecord track, ParsedTitle parsed)
    {
        Track = track;
        Parsed = parsed;
    }

    public TrackRecord Track { get; }
    internal ParsedTitle Parsed { get; }
    /// <summary>The Spotify track, once found: a later attempt records it without searching again.</summary>
    public SpotifyMatch? Found { get; internal set; }
    /// <summary>Times Spotify didn't play the song or respond, or the recording was interrupted, so far.</summary>
    internal int FailedAttempts { get; set; }
}

/// <summary>What became of a <see cref="SpotifyJob"/>.</summary>
/// <param name="RetryAt">Spotify played something else or didn't respond, or the recording kept being interrupted: record the song again then.</param>
/// <param name="FromYouTube">Not recorded: take the song from YouTube, noting <paramref name="WhyNotSpotify"/> if it needs checking.</param>
/// <param name="PausedBecause">
/// Why no song should be recorded before <paramref name="RetryAt"/> (Spotify played something else, likely Free's daily
/// limit, or didn't respond), to go before "Recording resumes at…"; null: other songs can go ahead.
/// </param>
public sealed record RecordOutcome(
    DateTimeOffset? RetryAt = null, bool FromYouTube = false, string? WhyNotSpotify = null, string? PausedBecause = null)
{
    public static readonly RecordOutcome Saved = new();
    public static readonly RecordOutcome TurnedOff = new(FromYouTube: true);
}

/// <summary>
/// Turns one playlist video into an audio file:
/// 1) record it from the Spotify app (when turned on and Spotify has the song), 2) otherwise find the official
/// album track on YouTube Music, 3) otherwise use the video's own audio; then download, encode to the chosen
/// format, tag, and save.
/// </summary>
public sealed class TrackProcessor(
    YtDlpClient ytDlp,
    YouTubeMusicClient youTubeMusic,
    SpotifyTrackResolver spotifyResolver,
    ISpotifyRecorder? spotifyRecorder,
    AudioEncoder encoder,
    VolumeLeveller leveller,
    HttpClient http,
    string workRoot)
{
    /// <summary>Matches at or above this are trusted; below it (but above the minimum) get flagged for review.</summary>
    private const double ConfidentScore = 0.85;

    /// <summary>
    /// Spotify Free has an unpublished daily limit on picking songs, and Spotify can hang for a while: wait it out a few
    /// times before giving up on Spotify for the song.
    /// </summary>
    internal const int RecordAttempts = 3;
    internal static readonly TimeSpan DidNotPlayRetryDelay = TimeSpan.FromHours(1);
    internal static readonly TimeSpan NotRespondingRetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Tries in a row (of any songs; recordings run one at a time) Spotify didn't respond to. Each pauses every song,
    /// so a Spotify that stays stuck would hold each for three pauses: after <see cref="RecordAttempts"/> in a row,
    /// the next songs go to YouTube until Spotify responds again.
    /// </summary>
    private int _notRespondingInARow;

    /// <summary>The last failure was the internet connection's, not Spotify's: it doesn't count.</summary>
    internal void ForgiveNotResponding() => _notRespondingInARow = Math.Max(0, _notRespondingInARow - 1);

    /// <summary>Why recordings pause, shown on the other songs (they'd fail the same way).</summary>
    internal const string NotRespondingPause = "Spotify didn't respond (restart it if this keeps happening)";
    internal const string PlaysElsewherePause = "Spotify plays on another device (in Spotify, choose This computer under Connect to a device)";

    private static readonly object OutputLock = new();

    /// <summary>A song waiting for the recorder (it records one at a time).</summary>
    internal const string InLineNote = "Waiting its turn: Spotify records one song at a time";
    /// <summary>A recording held back while an update waits to restart Songify.</summary>
    internal const string UpdateNote = "Recorded after Songify restarts for its update";
    /// <summary>The next song while the user paused recording.</summary>
    internal const string PausedNote = "Recording from Spotify is paused. Click the play button above the list to resume.";

    /// <summary>
    /// Processes a track the caller has already claimed (Status = Matching). Returns a job for
    /// <see cref="RecordAsync"/> when the song should be recorded from Spotify; otherwise the track is finished.
    /// </summary>
    /// <param name="afterRecording">
    /// The outcome of a recording that didn't work out (<see cref="RecordOutcome.FromYouTube"/>): Spotify is skipped.
    /// </param>
    public async Task<SpotifyJob?> ProcessAsync(
        TrackRecord track, AppSettings settings, CancellationToken ct, RecordOutcome? afterRecording = null)
    {
        var choice = await ChooseSourceAsync(track, settings, afterRecording, ct);
        if (choice is SpotifyJob job)
        {
            track.Status = TrackStatus.WaitingToRecord;
            track.Note = InLineNote;
            return job;
        }
        if (choice is SourcePlan plan)
            await InWorkDirAsync(track.VideoId, work => DownloadAndSaveAsync(track, plan, work, settings, ct));
        return null;
    }

    /// <summary>
    /// Looks a <see cref="SpotifyJob"/> up in the Spotify app, records it and saves it. Run one at a time: it plays the
    /// song in real time. If Spotify doesn't have the song, says to take it from YouTube. If Spotify played something else (e.g. the Free daily limit), says when to try again; the caller re-queues the
    /// job then, so one such song doesn't hold up the others. If Spotify can't record the song (or recording was turned
    /// off), says to take it from YouTube; the caller hands it back to the download workers with this outcome, so
    /// downloads don't hold up recordings. <paramref name="settings"/> is read live: a job may wait for days.
    /// While <paramref name="held"/> is true (an update waits to restart), a recording doesn't start. While the user
    /// paused recording (<see cref="AppSettings.SpotifyRecordingPaused"/>), one doesn't start either, and one under way
    /// stops and is recorded again once resumed. Once
    /// <paramref name="wanted"/> is false (the song was taken off the list), it's handled as if recording were turned off.
    /// </summary>
    public async Task<RecordOutcome> RecordAsync(
        SpotifyJob job, Func<AppSettings> settings, CancellationToken ct, Func<bool>? held = null, Func<bool>? wanted = null)
    {
        var track = job.Track;
        bool StillWanted() => settings().RecordFromSpotify && (wanted?.Invoke() ?? true);
        bool Paused() => settings().SpotifyRecordingPaused;
        if (!StillWanted() || spotifyRecorder is null)
            return RecordOutcome.TurnedOff; // while the job was waiting

        var outcome = RecordOutcome.Saved;
        await InWorkDirAsync("spotify-" + track.VideoId, async work =>
        {
            var options = new RecordingOptions(
                () => settings() is { SpotifyOnlyWhenIdle: true } s ? TimeSpan.FromMinutes(s.SpotifyIdleMinutes) : null,
                StillWanted,
                held ?? (() => false),
                Paused);
            void OnPhase(RecordingPhase phase, string? inUse)
            {
                track.Status = phase switch
                {
                    RecordingPhase.Searching => TrackStatus.Matching,
                    RecordingPhase.Recording => TrackStatus.Recording,
                    _ => TrackStatus.WaitingToRecord,
                };
                track.Note = phase != RecordingPhase.WaitingForIdle ? null
                    : inUse is null ? Paused() ? PausedNote : UpdateNote
                    : $"{(job.Found is null ? "Looked up and recorded" : "Recorded")} in Spotify once this PC has been idle for {settings().SpotifyIdleMinutes} min. Waiting because {inUse}.";
            }
            var song = new SpotifySongRequest(job.Parsed.Query, async (results, c) =>
            {
                var match = await spotifyResolver.ChooseAsync(job.Parsed, track.DurationSeconds, settings().MinMatchScore, results, c);
                // Chosen without its length (track pages unreadable): a later attempt may find a better version.
                if (match?.Track.DurationSeconds is not null) job.Found = match;
                return match;
            }, job.Found);

            SpotifyRecording recording;
            try
            {
                recording = await spotifyRecorder.RecordAsync(song, options, work, OnPhase, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = AfterFailure(job, ex);
                return;
            }
            _notRespondingInARow = 0;

            var current = settings();
            var output = AudioEncoder.PlanRecordingOutput(current.Format, current.BitrateKbps);
            var plan = SpotifyPlan(recording);
            await SaveAsync(track, plan, recording.Path, output, plan.Tags, work, current, ct);
        });
        return outcome;
    }

    /// <summary>What to do with a song the recorder failed (sets its note when it's tried again later).</summary>
    private RecordOutcome AfterFailure(SpotifyJob job, Exception ex)
    {
        var track = job.Track;
        var failure = (ex as SpotifyRecordingException)?.Failure;
        if (failure == SpotifyFailure.TurnedOff) return RecordOutcome.TurnedOff;
        // Any other answer (it searched, played something…) means Spotify responds again.
        var stuck = failure is SpotifyFailure.NotResponding or SpotifyFailure.PlaysElsewhere;
        _notRespondingInARow = stuck ? _notRespondingInARow + 1 : 0;
        if (failure == SpotifyFailure.NotFound) return new RecordOutcome(FromYouTube: true, WhyNotSpotify: NotOnSpotify);

        var worthRetrying = failure is SpotifyFailure.DidNotPlay or SpotifyFailure.Interrupted
                            || stuck && _notRespondingInARow < RecordAttempts;
        if (worthRetrying && ++job.FailedAttempts < RecordAttempts)
        {
            var retryAt = DateTimeOffset.Now + (stuck ? NotRespondingRetryDelay : DidNotPlayRetryDelay);
            track.Status = TrackStatus.WaitingToRecord;
            track.Note = $"{ex.Message} Trying again at {retryAt:t}.";
            AppLog.Warn($"{track.OriginalTitle}: {track.Note}");
            return new RecordOutcome(RetryAt: retryAt, PausedBecause: failure switch
            {
                SpotifyFailure.DidNotPlay => "Spotify didn't play the last song",
                SpotifyFailure.NotResponding => NotRespondingPause,
                SpotifyFailure.PlaysElsewhere => PlaysElsewherePause,
                _ => null, // interrupted by PC use: other songs can go ahead
            });
        }

        // Any other recorder failure (no sound device, capture error…) still leaves YouTube.
        var reason = ex is SpotifyRecordingException ? ex.Message : $"unexpected error ({ex.Message})";
        AppLog.Warn($"Spotify recording failed for \"{track.OriginalTitle}\": {reason}");
        return new RecordOutcome(FromYouTube: true, WhyNotSpotify: $"Spotify recording failed: {reason.TrimEnd('.')}");
    }

    /// <summary>Reads the tags of a saved song's file.</summary>
    public Task<FileTags> ReadSavedTagsAsync(TrackRecord track, CancellationToken ct) =>
        encoder.ReadTagsAsync(SavedFile(track), ct);

    /// <summary>The file name (without extension) a saved song gets from the template; the edit dialog previews it.</summary>
    public static string FileBaseName(TrackRecord track, TrackTags tags, AppSettings settings) =>
        FileNamer.BuildBaseName(settings.FileNameTemplate, tags, track.MatchedVideoId ?? track.VideoId);

    /// <summary>Video IDs being edited: a second save of the same song would race the first one's file moves.</summary>
    private readonly HashSet<string> _editing = [];

    /// <summary>A song's tags are being saved (an update must not restart Songify now).</summary>
    public bool IsEditing
    {
        get { lock (_editing) return _editing.Count > 0; }
    }

    /// <summary>This song's file is being saved by an edit or moved to the library right now.</summary>
    public bool IsBeingSaved(TrackRecord track)
    {
        lock (_editing) return _editing.Contains(track.VideoId);
    }

    /// <summary>
    /// Writes new tags into a saved song's file (the audio is copied, not re-encoded; other tags and the cover are
    /// kept), renames it from the file name template, and marks the song checked. If the file can't be replaced
    /// (open in a player, read-only), nothing changes.
    /// </summary>
    public async Task EditAsync(TrackRecord track, TrackTags tags, AppSettings settings, CancellationToken ct)
    {
        var path = SavedFile(track);
        lock (_editing)
        {
            if (!_editing.Add(track.VideoId)) throw new InvalidOperationException("This song is already being saved.");
        }
        try
        {
            var extension = Path.GetExtension(path);
            var baseName = FileBaseName(track, tags, settings);
            await InWorkDirAsync("edit-" + track.VideoId, async work =>
            {
                var current = await encoder.ReadTagsAsync(path, ct);
                if (current.Tags != tags)
                {
                    var edited = Path.Combine(work, "edited" + extension);
                    await encoder.RewriteAsync(path, edited, AudioEncoder.PlanRetag(extension), current, tags, work, ct);
                    await Task.Run(() => FileSwap.Replace(edited, path), ct); // copying a big file must not freeze the window
                    AppLog.Info($"Edited the tags of {Path.GetFileName(path)}");
                }

                string? renameProblem = null;
                var finalPath = path;
                if (!FileNamer.HasBaseName(Path.GetFileName(path), baseName, extension))
                    (finalPath, renameProblem) = await Task.Run(() => Rename(path, baseName), ct);

                ApplyTags(track, tags);
                track.FilePath = finalPath;
                track.MarkChecked();
                if (renameProblem is not null) track.Note = renameProblem;
            });
        }
        finally
        {
            lock (_editing) _editing.Remove(track.VideoId);
        }
    }

    /// <summary>
    /// Moves a song waiting in the recording folder to the music folder (<see cref="AppSettings.OutputFolder"/>), under
    /// the same name, or "(2)"… if the library has one. The song keeps its "check" flag: moving and checking are apart.
    /// </summary>
    /// <exception cref="InvalidOperationException">It isn't waiting to be moved, is being edited, or its file is gone.</exception>
    /// <exception cref="IOException">The file couldn't be moved (open in a player, say): it stays where it was.</exception>
    public async Task MoveToLibraryAsync(TrackRecord track, AppSettings settings)
    {
        if (!track.CanMoveToLibrary) throw new InvalidOperationException("It isn't waiting in the recording folder.");
        lock (_editing)
        {
            if (!_editing.Add(track.VideoId)) throw new InvalidOperationException("It's being saved right now.");
        }
        try
        {
            var path = SavedFile(track); // once no edit can rename it anymore
            // Off the window's thread: a move to another drive copies the file. Not cancelled: once started, it finishes.
            var target = await Task.Run(() =>
            {
                Directory.CreateDirectory(settings.OutputFolder);
                lock (OutputLock)
                {
                    var moved = FileNamer.UniquePath(settings.OutputFolder, Path.GetFileNameWithoutExtension(path), Path.GetExtension(path), ownPath: path);
                    try
                    {
                        // Both settings may name the same folder: the song is then in the library already.
                        if (!string.Equals(moved, path, StringComparison.OrdinalIgnoreCase)) File.Move(path, moved);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        throw new IOException(ex.Message, ex);
                    }
                    return moved;
                }
            }, CancellationToken.None);
            track.FilePath = target;
            track.InRecordingFolder = false;
            AppLog.Info($"Moved {Path.GetFileName(target)} to the library");
        }
        finally
        {
            lock (_editing) _editing.Remove(track.VideoId);
        }
    }

    private static string SavedFile(TrackRecord track) =>
        track.Status == TrackStatus.Done && track.FilePath is { } path && File.Exists(path)
            ? path
            : throw new InvalidOperationException("The saved file isn't there anymore. It may have been moved, renamed or deleted.");

    /// <summary>Renames a saved file to the template's name. Returns the path it ends up at, and why not if it couldn't.</summary>
    private static (string Path, string? Problem) Rename(string path, string baseName)
    {
        var folder = Path.GetDirectoryName(path)!;
        lock (OutputLock)
        {
            var target = FileNamer.UniquePath(folder, baseName, Path.GetExtension(path), ownPath: path);
            try
            {
                File.Move(path, target);
                return (target, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"Couldn't rename {Path.GetFileName(path)}: {ex.Message}");
                return (path, $"Saved the new tags but couldn't rename the file: {ex.Message}");
            }
        }
    }

    private static void ApplyTags(TrackRecord track, TrackTags tags)
    {
        track.Artist = tags.Artist;
        track.Title = tags.Title;
        track.Album = tags.Album;
    }

    /// <summary>Runs <paramref name="action"/> in a fresh temp folder that is deleted afterwards.</summary>
    private Task InWorkDirAsync(string name, Func<string, Task> action) => WorkDir.RunAsync(workRoot, name, action);

    private async Task DownloadAndSaveAsync(TrackRecord track, SourcePlan plan, string work, AppSettings settings, CancellationToken ct)
    {
        track.Status = TrackStatus.Downloading;
        var audio = await ytDlp.DownloadAudioAsync(plan.Id, plan.Source == TrackSource.YouTubeMusic, work, ct);
        var output = AudioEncoder.PlanOutput(settings.Format, settings.BitrateKbps, audio.Codec, audio.BitrateKbps);
        await SaveAsync(track, plan, audio.Path, output, WithDownloadedTags(plan.Tags, plan.Source, audio), work, settings, ct);
    }

    private async Task SaveAsync(
        TrackRecord track, SourcePlan plan, string input, OutputPlan output, TrackTags tags, string work,
        AppSettings settings, CancellationToken ct)
    {
        var cover = output.Cover != CoverEmbedding.None ? await TryDownloadCoverAsync(plan.CoverUrls, work, ct) : null;

        track.Status = TrackStatus.Encoding;
        var extension = output.Extension;
        var encoded = Path.Combine(work, "encoded" + extension);
        var (level, notLevelled) = settings.LevelOnSave
            ? await leveller.PlanSaveAsync(input, output, settings.LevelTargetLufs, ct)
            : (null, null);
        await encoder.EncodeAsync(input, encoded, VolumeLeveller.WithGain(output, level), tags, cover, work, ct);
        double? applied = level is null ? null : await VolumeLeveller.ApplyAfterEncodingAsync(encoded, level, ct);
        var levelled = applied is { } db ? $", {db:+0.0;-0.0} dB"
            : notLevelled is not null ? $", at its own volume: {notLevelled.TrimEnd('.')}"
            : "";

        // New songs wait in the recording folder until the user moves them to the library (MoveToLibraryAsync).
        Directory.CreateDirectory(settings.RecordingFolder);
        var baseName = FileNamer.BuildBaseName(settings.FileNameTemplate, tags, plan.Id);
        string finalPath;
        lock (OutputLock) // two workers may produce the same name at once
        {
            finalPath = FileNamer.UniquePath(settings.RecordingFolder, baseName, extension);
            File.Move(encoded, finalPath);
        }

        track.Source = plan.Source;
        track.MatchedVideoId = plan.Id;
        ApplyTags(track, tags);
        track.MatchScore = plan.Score;
        track.NeedsReview = plan.NeedsReview;
        track.Note = plan.Note;
        track.FilePath = finalPath;
        track.InRecordingFolder = true;
        track.Quality = output.Quality;
        track.Status = TrackStatus.Done;
        AppLog.Info($"Saved {Path.GetFileName(finalPath)} ({plan.Source}{levelled})");
    }

    /// <summary>
    /// For album tracks, the official "Provided to YouTube" description names the real album (search
    /// results show a single's track title there) and the year. Video fallbacks keep what we parsed:
    /// their album/year may describe a different recording (Content ID) or a premiere date.
    /// </summary>
    public static TrackTags WithDownloadedTags(TrackTags planned, TrackSource source, DownloadedAudio audio) =>
        source == TrackSource.YouTubeMusic
            ? planned with { Album = audio.Album ?? planned.Album, Year = audio.ReleaseYear ?? planned.Year }
            : planned;

    /// <param name="Id">YouTube video ID to download, or the Spotify track ID for a recording.</param>
    internal sealed record SourcePlan(
        TrackSource Source, string Id, TrackTags Tags, IReadOnlyList<string> CoverUrls,
        double? Score, bool NeedsReview, string? Note);

    /// <summary>Whether the Spotify app is missing although recording from it is on (shown in the settings).</summary>
    public bool SpotifyMissing => spotifyRecorder is { IsInstalled: false };

    private int _loggedSpotifyMissing;

    /// <summary>A <see cref="SourcePlan"/>, a <see cref="SpotifyJob"/>, or null when the track failed.</summary>
    internal async Task<object?> ChooseSourceAsync(
        TrackRecord track, AppSettings settings, RecordOutcome? afterRecording, CancellationToken ct)
    {
        var parsed = TitleParser.Parse(track.OriginalTitle, track.Channel);

        string? whyNotSpotify = null;
        if (afterRecording is { FromYouTube: true })
        {
            whyNotSpotify = afterRecording.WhyNotSpotify;
        }
        else if (settings.RecordFromSpotify && spotifyRecorder is not null && !track.SkipSpotify)
        {
            if (!spotifyRecorder.IsInstalled)
            {
                // Don't queue a recording that can only fail, after maybe waiting for the PC to be idle. The settings
                // say Spotify is missing, so this isn't repeated in every song's note.
                if (Interlocked.Exchange(ref _loggedSpotifyMissing, 1) == 0)
                    AppLog.Warn("The Spotify app isn't installed, so songs come from YouTube Music");
            }
            else
            {
                // The recorder looks it up in the Spotify app (once the PC is idle: that brings Spotify to the front)
                // and hands it back if Spotify doesn't have it.
                return new SpotifyJob(track, parsed);
            }
        }

        return await ChooseYouTubeAsync(track, parsed, whyNotSpotify, settings, ct);
    }

    /// <summary>
    /// The YouTube Music album track, else the video's own audio; null when the track failed.
    /// <paramref name="whyNotSpotify"/> (when Spotify recording is on) is added to the note of a song to check,
    /// after the reason to check it; a confident album track needs no note.
    /// </summary>
    private async Task<SourcePlan?> ChooseYouTubeAsync(
        TrackRecord track, ParsedTitle parsed, string? whyNotSpotify, AppSettings settings, CancellationToken ct)
    {
        IReadOnlyList<MusicTrack> candidates;
        try
        {
            candidates = await youTubeMusic.SearchSongsAsync(parsed.Query, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // A temporary outage must not turn the whole queue into video-audio fallbacks.
            throw new InvalidOperationException($"YouTube Music search failed ({ex.Message}). Try again later.", ex);
        }

        // The playlist item is itself an album track (an "Artist - Topic" upload).
        var same = candidates.FirstOrDefault(c => c.VideoId == track.VideoId);
        if (same is not null)
            return MusicPlan(same, 1.0, needsReview: false, note: null);

        var best = TrackMatcher.Best(parsed, track.DurationSeconds, candidates);
        if (best is not null && best.Score >= settings.MinMatchScore)
        {
            var confident = best.Score >= ConfidentScore;
            AppLog.Info($"Matched \"{track.OriginalTitle}\" → {best.Track.Artists} - {best.Track.Title} ({best.Score:0.00})");
            return MusicPlan(best.Track, best.Score, !confident,
                confident ? null : Notes("Lower-confidence match; check it's the right song", whyNotSpotify));
        }

        if (track.Channel?.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase) == true)
        {
            // Album audio even though search didn't return it.
            return new SourcePlan(TrackSource.YouTubeMusic, track.VideoId, VideoTags(track, parsed),
                YouTubeUrls.Thumbnails(track.VideoId), null, false, null);
        }

        var note = Notes(best is null
            ? "No YouTube Music results"
            : $"No confident YouTube Music match (best {best.Score:0.00}: {best.Track.Artists} - {best.Track.Title})", whyNotSpotify)!;
        return VideoPlan(track, parsed, note, settings);
    }

    /// <summary>Joins note sentences, skipping missing ones; null when there are none.</summary>
    private static string? Notes(params string?[] parts) =>
        parts.Where(p => p is not null).ToList() is { Count: > 0 } present ? string.Join(". ", present) : null;

    /// <summary>The video's own audio, or null (track marked failed) when that fallback is turned off.</summary>
    private static SourcePlan? VideoPlan(TrackRecord track, ParsedTitle parsed, string note, AppSettings settings)
    {
        if (!settings.AllowVideoFallback)
        {
            track.Note = note + ". Saving the video's audio is turned off.";
            track.Status = TrackStatus.Failed;
            AppLog.Warn($"{track.OriginalTitle}: {track.Note}");
            return null;
        }

        AppLog.Info($"Using video audio for \"{track.OriginalTitle}\": {note}");
        // No score: the rejected candidate's score would read as a score for the saved video audio.
        return new SourcePlan(TrackSource.YouTubeVideo, track.VideoId, VideoTags(track, parsed), YouTubeUrls.Thumbnails(track.VideoId),
            null, true, note + ". Used the video's audio; it may include music-video extras.");
    }

    private static TrackTags VideoTags(TrackRecord track, ParsedTitle parsed) =>
        new(parsed.Title, parsed.Artist, null, parsed.Artist, YouTubeUrls.Video(track.VideoId));

    private static SourcePlan MusicPlan(MusicTrack match, double score, bool needsReview, string? note)
    {
        var tags = new TrackTags(match.Title, match.Artists, match.Album, match.PrimaryArtist, YouTubeUrls.Music(match.VideoId));
        var covers = new List<string>();
        if (match.ThumbnailUrl is not null) covers.Add(match.ThumbnailUrl);
        covers.AddRange(YouTubeUrls.Thumbnails(match.VideoId));
        return new SourcePlan(TrackSource.YouTubeMusic, match.VideoId, tags, covers, score, needsReview, note);
    }

    internal const string NotOnSpotify = "Not found on Spotify";

    /// <summary>What a recording is saved as: tags from the track page, album and album artist from what Spotify played.</summary>
    internal static SourcePlan SpotifyPlan(SpotifyRecording recording)
    {
        var match = recording.Match;
        var t = match.Track;
        var tags = new TrackTags(t.Title, t.Artist, recording.Album, recording.AlbumArtist ?? t.LeadArtist, SpotifyTrack.Url(t.Id), t.Year);
        var confident = match.Score >= ConfidentScore;
        return new SourcePlan(TrackSource.Spotify, t.Id, tags, t.CoverUrl is null ? [] : [t.CoverUrl], match.Score,
            !confident, confident ? null : "Lower-confidence Spotify match; check it's the right song");
    }

    /// <summary>Cover art is nice-to-have: any failure just means no cover.</summary>
    private async Task<string?> TryDownloadCoverAsync(IReadOnlyList<string> urls, string work, CancellationToken ct)
    {
        foreach (var url in urls)
        {
            try
            {
                using var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) continue;
                var path = Path.Combine(work, "cover.jpg");
                await File.WriteAllBytesAsync(path, await response.Content.ReadAsByteArrayAsync(ct), ct);
                return path;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
            }
        }
        return null;
    }
}
