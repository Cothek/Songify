using System.Collections.Concurrent;
using System.ComponentModel;
using System.Threading.Channels;
using Songify.Core.Audio;
using Songify.Core.Infrastructure;
using Songify.Core.Models;
using Songify.Core.Spotify;
using Songify.Core.Tools;
using Songify.Core.Updates;
using Songify.Core.YouTube;

namespace Songify.Core.Processing;

/// <summary>
/// Owns settings and the track library, polls playlists for new videos, and runs the
/// download workers. Thread-safe; events fire on background threads.
/// </summary>
public sealed class SongifyService : IAsyncDisposable
{
    private static readonly TimeSpan YtDlpUpdateInterval = TimeSpan.FromDays(1);
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(10);

    private readonly AppPaths _paths;
    private readonly HttpClient _http;
    private readonly ToolManager _tools;
    private readonly YtDlpClient _ytDlp;
    private readonly TrackProcessor _processor;
    private readonly VolumeLeveller _leveller;
    private readonly InternetConnection _internet;

    private readonly object _gate = new();          // guards _tracks, _byId, _enqueued, _parked, _running
    private readonly object _settingsGate = new();  // guards settings read-modify-write and its file
    private readonly List<TrackRecord> _tracks;
    private readonly Dictionary<string, TrackRecord> _byId;
    private readonly HashSet<string> _enqueued = [];
    /// <summary>Queued songs set aside because they're no longer listed; queued again if their playlist comes back.</summary>
    private readonly HashSet<string> _parked = [];
    private readonly Channel<TrackRecord> _queue = Channel.CreateUnbounded<TrackRecord>();
    private readonly Channel<SpotifyJob> _recordings = Channel.CreateUnbounded<SpotifyJob>(); // one recorder
    /// <summary>Songs handed back by the recorder to come from YouTube, by video ID (not kept across restarts).</summary>
    private readonly ConcurrentDictionary<string, RecordOutcome> _fromYouTube = new();
    /// <summary>Set when Spotify played something else (likely Free's daily limit): no recording starts before it.</summary>
    private (DateTimeOffset Until, string Because) _recordingsPaused; // recorder loop only
    private readonly SemaphoreSlim _pollSignal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _saveTimer;
    private readonly List<Task> _running = [];
    private volatile AppSettings _settings;
    private volatile bool _manualCheckRequested;
    private volatile bool _disposed;
    private int _savePending;

    public event Action<TrackRecord>? TrackAdded;
    public event Action<string>? StatusChanged;
    /// <summary>A playlist's name was found or changed: its link and the new name.</summary>
    public event Action<string, string>? PlaylistTitleChanged;

    public AppSettings Settings => _settings;
    public AppUpdater Updater { get; }

    /// <summary>Set while an update waits for work to finish: workers don't start new songs.</summary>
    private volatile TaskCompletionSource? _hold;
    private volatile bool _toolsReady; // set by StartAsync on a background thread, read from the UI
    public bool ToolsReady { get => _toolsReady; private set => _toolsReady = value; }

    /// <summary>The Spotify app isn't installed, so recording from it can't work.</summary>
    public bool SpotifyMissing => _processor.SpotifyMissing;

    /// <param name="spotifyRecorder">Null where Spotify recording isn't available; the setting then has no effect.</param>
    public SongifyService(AppPaths paths, ISpotifyRecorder? spotifyRecorder = null)
    {
        _paths = paths;
        _paths.EnsureCreated();
        AppLog.FilePath = paths.LogFile;

        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        _internet = new InternetConnection();
        spotifyRecorder?.RecoverFromCrash(); // after logging is set up
        Updater = new AppUpdater(_http, paths.LocalDir);
        _tools = new ToolManager(paths.ToolsDir, _http);
        _ytDlp = new YtDlpClient(_tools);
        var encoder = new AudioEncoder(_tools);
        _leveller = new VolumeLeveller(encoder, _tools, paths.WorkDir);
        _processor = new TrackProcessor(_ytDlp, new YouTubeMusicClient(_http), new SpotifyTrackResolver(_http), spotifyRecorder,
            encoder, _leveller, _http, paths.WorkDir);

        _settings = (JsonFile.Load<AppSettings>(paths.SettingsFile) ?? new AppSettings()).Sanitize();
        _tracks = (JsonFile.Load<List<TrackRecord>>(paths.LibraryFile) ?? [])
            .Where(t => !string.IsNullOrEmpty(t.VideoId))
            .DistinctBy(t => t.VideoId)
            .ToList();
        _byId = _tracks.ToDictionary(t => t.VideoId);
        foreach (var track in _tracks)
        {
            // Work interrupted by a previous exit starts over.
            if (track.IsInProgress) track.Status = TrackStatus.Queued;
            // What it waited for ("Waiting its turn…", the connection, the PC to be idle) no longer holds.
            if (track.Status == TrackStatus.Queued) track.Note = null;
            track.PropertyChanged += OnTrackChanged;
        }
        _saveTimer = new Timer(_ => SaveLibrary(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public IReadOnlyList<TrackRecord> GetTracks()
    {
        lock (_gate) return [.. _tracks];
    }

    /// <summary>Downloads missing tools, then starts the workers and the playlist monitor.</summary>
    public async Task StartAsync()
    {
        var ct = _cts.Token;
        try
        {
            ClearWorkDir();
            await _tools.EnsureAsync(new Progress<string>(Report), ct);
            await UpdateYtDlpIfDueAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            AppLog.Error("Could not download the tools Songify needs (yt-dlp, ffmpeg, Deno). Check your internet connection and restart Songify", ex);
            Report("Tool download failed. See the activity log.");
            return;
        }
        ToolsReady = true;

        lock (_gate)
        {
            if (_disposed) return;
            for (var i = 0; i < Math.Max(1, _settings.MaxParallelDownloads); i++)
                _running.Add(Task.Run(() => WorkerAsync(ct)));
            _running.Add(Task.Run(() => RecorderAsync(ct)));
            _running.Add(Task.Run(() => MonitorAsync(ct)));
        }
        foreach (var track in GetTracks().Where(t => t.Status == TrackStatus.Queued))
            Enqueue(track);
        Report("Ready");
    }

    /// <summary>Atomically edits a copy of the settings, swaps it in, and saves it.</summary>
    public void UpdateSettings(Action<AppSettings> edit)
    {
        AppSettings previous, next;
        lock (_settingsGate)
        {
            previous = _settings;
            next = previous.Clone();
            edit(next);
            _settings = next;
            try
            {
                JsonFile.Save(_paths.SettingsFile, next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("Could not save settings", ex);
            }
        }
        if (previous.PollIntervalMinutes != next.PollIntervalMinutes || previous.MonitoringEnabled != next.MonitoringEnabled)
            _pollSignal.Release(); // re-arm the wait with the new interval
        if (!previous.Playlists.SequenceEqual(next.Playlists)) RequeueParked(); // a playlist came back
    }

    /// <summary>Queues again the songs set aside (<see cref="_parked"/>) that are listed again.</summary>
    private void RequeueParked()
    {
        lock (_gate)
        {
            foreach (var id in _parked.ToList())
            {
                var track = _byId[id];
                if (!IsListed(track)) continue;
                _parked.Remove(id);
                Enqueue(track);
            }
        }
    }

    public void CheckNow()
    {
        _manualCheckRequested = true;
        _pollSignal.Release();
    }

    /// <summary>
    /// Whether a song shows in the list and gets saved: the user hasn't removed it, and its playlist is still in the list
    /// (songs from before Songify noted their playlist always are).
    /// </summary>
    public bool IsListed(TrackRecord track) => !track.Removed && HasPlaylist(track.PlaylistUrl);

    private bool HasPlaylist(string? url) => url is null || _settings.Playlists.Contains(url, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes a song off the list for good (<see cref="TrackRecord.Removed"/>); its file stays. A song not yet saved isn't
    /// saved. False, and nothing changes, while it's being saved.
    /// </summary>
    public bool Remove(TrackRecord track) => track.TryRemove();

    /// <summary>Re-queues a failed track. Ignored for tracks in any other state.</summary>
    public void Retry(TrackRecord track)
    {
        if (track.TryResetForRetry()) Enqueue(track);
    }

    /// <summary>
    /// Saves a saved or failed song again. Its file goes first, through <paramref name="recycle"/> (to the Recycle Bin),
    /// so the new one takes its name rather than "(2)". With <paramref name="skipSpotify"/> the song comes from YouTube
    /// Music (else the video's audio), not Spotify. False, and nothing changes, if the song is queued or being worked on.
    /// </summary>
    /// <exception cref="IOException">From <paramref name="recycle"/>: the file is still there, and the song is unchanged.</exception>
    public bool Redo(TrackRecord track, bool skipSpotify, Action<string> recycle)
    {
        if (track.Status is not (TrackStatus.Done or TrackStatus.Failed)) return false;
        // Its file is being rewritten by an edit or moved to the library: recycling it now would break that.
        if (_processor.IsBeingSaved(track)) return false;
        if (track.FilePath is { } path && File.Exists(path)) recycle(path);
        if (!track.TryResetForRedo(skipSpotify)) return false;
        Enqueue(track);
        return true;
    }

    /// <summary>Moves a saved song from the recording folder to the music folder (see <see cref="TrackProcessor.MoveToLibraryAsync"/>).</summary>
    public Task MoveToLibraryAsync(TrackRecord track) => _processor.MoveToLibraryAsync(track, _settings);

    /// <summary>Reads a saved song's tags from its file.</summary>
    public Task<FileTags> ReadTagsAsync(TrackRecord track)
    {
        EnsureToolsReady();
        return _processor.ReadSavedTagsAsync(track, _cts.Token);
    }

    /// <summary>Writes new tags into a saved song's file, renames it from the file name template, and marks it checked.</summary>
    public Task EditAsync(TrackRecord track, TrackTags tags)
    {
        EnsureToolsReady();
        return _processor.EditAsync(track, tags, _settings, _cts.Token);
    }

    /// <summary>
    /// Measures and changes the volume of audio files (any folder, not just Songify's). Not while an update waits to
    /// restart: like new songs, levelling waits until after it.
    /// </summary>
    public VolumeLeveller GetLeveller()
    {
        EnsureToolsReady();
        if (IsHeld) throw new InvalidOperationException("Songify is about to restart for an update. Try again after it.");
        return _leveller;
    }

    /// <summary>
    /// Stops starting new songs (queued ones stay queued, also across a restart) and waits until no song is being
    /// matched, downloaded, converted, recorded or having its tags edited. Reports how many still are. A recording
    /// that is still waiting for the PC to be idle doesn't count: while held it won't start, and after a restart
    /// it simply starts over.
    /// </summary>
    public async Task HoldAndWaitUntilIdleAsync(IProgress<int>? busy, CancellationToken ct)
    {
        _hold ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Idle twice in a row: a worker or the recorder that checked the hold just before it was set has had
        // time to show up as busy.
        for (var idleChecks = 0; idleChecks < 2;)
        {
            var count = GetTracks().Count(t => t.IsActive) + (_processor.IsEditing ? 1 : 0);
            busy?.Report(count);
            idleChecks = count == 0 ? idleChecks + 1 : 0;
            await Task.Delay(IdlePoll, ct);
        }
    }

    private static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(500);

    private bool IsHeld => _hold is not null;

    /// <summary>Undoes <see cref="HoldAndWaitUntilIdleAsync"/> (the update was cancelled or failed).</summary>
    public void ResumeWork() => Interlocked.Exchange(ref _hold, null)?.TrySetResult();

    private Task WaitWhileHeldAsync(CancellationToken ct) => _hold is { } hold ? hold.Task.WaitAsync(ct) : Task.CompletedTask;

    private void EnsureToolsReady()
    {
        if (!ToolsReady)
            throw new InvalidOperationException("Songify is still downloading the tools it needs. Try again in a minute.");
    }

    private void Enqueue(TrackRecord track)
    {
        lock (_gate)
        {
            if (!_enqueued.Add(track.VideoId)) return;
        }
        _queue.Writer.TryWrite(track);
    }

    private async Task MonitorAsync(CancellationToken ct)
    {
        var lastCheck = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var interval = TimeSpan.FromMinutes(Math.Max(1, _settings.PollIntervalMinutes));
            // Monitoring off: sleep until "Check now" or a settings change.
            var wait = _settings.MonitoringEnabled ? lastCheck + interval - DateTimeOffset.Now : Timeout.InfiniteTimeSpan;
            if (wait == Timeout.InfiniteTimeSpan || wait > TimeSpan.Zero)
            {
                try { await _pollSignal.WaitAsync(wait, ct); }
                catch (OperationCanceledException) { return; }
                while (_pollSignal.Wait(0)) { } // collapse bursts of signals into one wake-up
            }

            var manual = _manualCheckRequested;
            _manualCheckRequested = false;
            var due = _settings.MonitoringEnabled && DateTimeOffset.Now - lastCheck >= interval;
            if (!manual && !due) continue;

            try
            {
                await UpdateYtDlpIfDueAsync(ct);
                await CheckPlaylistsAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            lastCheck = DateTimeOffset.Now;
        }
    }

    private async Task UpdateYtDlpIfDueAsync(CancellationToken ct)
    {
        var last = _settings.LastToolUpdateCheck;
        if (last is not null && DateTimeOffset.Now - last < YtDlpUpdateInterval) return;
        Report("Checking for yt-dlp updates…");
        await _tools.UpdateYtDlpAsync(ct);
        UpdateSettings(s => s.LastToolUpdateCheck = DateTimeOffset.Now);
    }

    private async Task CheckPlaylistsAsync(CancellationToken ct)
    {
        var playlists = _settings.Playlists;
        if (playlists.Count == 0) { Report("Add a playlist to get started"); return; }

        Report("Checking playlists…");
        var added = 0;
        foreach (var url in playlists)
        {
            try
            {
                var info = await _ytDlp.GetPlaylistAsync(url, ct);
                RememberTitle(url, info.Title);
                foreach (var entry in info.Entries)
                    if (TryAdd(entry, url)) added++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Error($"Could not read playlist {url}", ex);
            }
        }
        if (added > 0) AppLog.Info($"Found {added} new video(s)");
        Report($"Last checked {DateTime.Now:t}");
    }

    /// <summary>Saves a playlist's name when YouTube reports a new one, unless the playlist was removed meanwhile.</summary>
    internal void RememberTitle(string url, string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || _settings.PlaylistTitles.GetValueOrDefault(url) == title) return;
        var kept = false;
        UpdateSettings(s =>
        {
            if (!s.Playlists.Contains(url)) return;
            s.PlaylistTitles[url] = title;
            kept = true;
        });
        if (kept) PlaylistTitleChanged?.Invoke(url, title);
    }

    /// <summary>
    /// Adds a video found on a playlist, unless Songify knows it already. A known song whose playlist was removed moves to
    /// this one, and a queued song set aside then (<see cref="_parked"/>) is queued again.
    /// </summary>
    internal bool TryAdd(VideoEntry entry, string playlistUrl)
    {
        TrackRecord track;
        lock (_gate)
        {
            if (_byId.TryGetValue(entry.Id, out var known))
            {
                if (HasPlaylist(known.PlaylistUrl)) return false;
                known.PlaylistUrl = playlistUrl;
                if (IsListed(known) && _parked.Remove(known.VideoId)) Enqueue(known);
                return false;
            }
            track = new TrackRecord
            {
                VideoId = entry.Id,
                OriginalTitle = entry.Title,
                Channel = entry.Channel,
                DurationSeconds = entry.DurationSeconds,
                PlaylistUrl = playlistUrl,
            };
            track.PropertyChanged += OnTrackChanged;
            _tracks.Add(track);
            _byId.Add(track.VideoId, track);
        }
        ScheduleSave();
        TrackAdded?.Invoke(track);
        Enqueue(track);
        return true;
    }

    private async Task WorkerAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var track in _queue.Reader.ReadAllAsync(ct))
            {
                await WaitWhileHeldAsync(ct);
                if (!TakeFromQueue(track)) continue;
                if (!track.TryClaim()) continue; // already handled or no longer queued
                _fromYouTube.TryRemove(track.VideoId, out var afterRecording);
                var job = await RunAsync(track, () => _processor.ProcessAsync(track, _settings, ct, afterRecording), _internet,
                    requeue: () => RequeueDownload(track, afterRecording), ct);
                if (job is not null) _recordings.Writer.TryWrite(job);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// A worker's next song: false if it's no longer listed (removed, or its playlist was). It then stays queued; unless
    /// removed, it's set aside until its playlist is back (<see cref="RequeueParked"/>, <see cref="TryAdd"/>).
    /// </summary>
    internal bool TakeFromQueue(TrackRecord track)
    {
        lock (_gate)
        {
            _enqueued.Remove(track.VideoId);
            if (IsListed(track)) return true;
            if (!track.Removed)
            {
                _parked.Add(track.VideoId);
                return false;
            }
        }
        _fromYouTube.TryRemove(track.VideoId, out _); // never needed again
        return false;
    }

    /// <summary>The download queue, for tests.</summary>
    internal ChannelReader<TrackRecord> Queue => _queue.Reader;

    /// <summary>Spotify recordings play in real time through one app, so they run one at a time here.</summary>
    private async Task RecorderAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in _recordings.Reader.ReadAllAsync(ct))
            {
                await WaitWhileHeldAsync(ct);
                await WaitWhileRecordingsPausedAsync(job.Track, ct);
                // A song no longer listed isn't recorded (also one that stops being listed while it waits for the PC
                // to be idle): RecordAsync says "turned off".
                var outcome = await RunAsync(job.Track,
                    () => _processor.RecordAsync(job, () => _settings, ct, () => IsHeld, () => IsListed(job.Track)), _internet,
                    requeue: () => RequeueRecording(job), ct);
                if (outcome == RecordOutcome.TurnedOff && !IsListed(job.Track))
                {
                    // Back to the queue, where the workers set it aside; not marked to come from YouTube, so it's
                    // recorded from Spotify if its playlist comes back.
                    job.Track.Note = null;
                    job.Track.Status = TrackStatus.Queued;
                    Enqueue(job.Track);
                }
                else if (outcome is { RetryAt: not null } or { FromYouTube: true, WhyNotSpotify: not null }
                    && !await _internet.IsConnectedAsync(ct))
                {
                    // Spotify stopped because the connection did: that doesn't use up an attempt or give up on Spotify.
                    if (outcome.RetryAt is not null) job.FailedAttempts--;
                    _processor.ForgiveNotResponding();
                    await WaitForConnectionAsync(job.Track, _internet, outcome.WhyNotSpotify ?? outcome.PausedBecause ?? "the recording was interrupted", ct);
                    RequeueRecording(job);
                }
                else if (outcome?.RetryAt is { } at)
                {
                    // Spotify Free's daily limit, or a hung Spotify, stops every song, not just this one: wait it out
                    // before trying others.
                    if (outcome.PausedBecause is { } because) _recordingsPaused = (at, because);
                    _ = RequeueAtAsync(job, at, ct);
                }
                else if (outcome is { FromYouTube: true })
                {
                    // Downloads run on the workers, in parallel, without holding up the next recording.
                    _fromYouTube[job.Track.VideoId] = outcome;
                    job.Track.Note = null; // "…once this PC has been idle…" or "Waiting its turn…" no longer applies
                    job.Track.Status = TrackStatus.Queued;
                    Enqueue(job.Track);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Waits out <see cref="_recordingsPaused"/>, or until recording is turned off (the job then goes to YouTube).</summary>
    private async Task WaitWhileRecordingsPausedAsync(TrackRecord track, CancellationToken ct)
    {
        var (until, because) = _recordingsPaused;
        if (until <= DateTimeOffset.Now || !_settings.RecordFromSpotify) return;
        track.Note = $"{because}. Recording resumes at {until:t}.";
        try
        {
            while (DateTimeOffset.Now < until && _settings.RecordFromSpotify)
            {
                var left = until - DateTimeOffset.Now;
                if (left <= TimeSpan.Zero) break;
                await Task.Delay(left < TimeSpan.FromSeconds(15) ? left : TimeSpan.FromSeconds(15), ct);
            }
        }
        finally
        {
            track.Note = null; // also on exit, so the library doesn't keep a stale time
        }
    }

    /// <summary>Puts a job back in the recording queue later; on exit the track restarts from Queued next launch.</summary>
    private async Task RequeueAtAsync(SpotifyJob job, DateTimeOffset at, CancellationToken ct)
    {
        try
        {
            var wait = at - DateTimeOffset.Now;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            job.Track.Note = TrackProcessor.InLineNote; // not "Trying again at…" any more
            _recordings.Writer.TryWrite(job);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Back to the download workers after a lost connection, still skipping Spotify if a recording already failed.</summary>
    private void RequeueDownload(TrackRecord track, RecordOutcome? afterRecording)
    {
        if (afterRecording is not null) _fromYouTube[track.VideoId] = afterRecording;
        Enqueue(track);
    }

    /// <summary>Back to the recorder after a lost connection.</summary>
    private void RequeueRecording(SpotifyJob job)
    {
        job.Track.Status = TrackStatus.WaitingToRecord;
        job.Track.Note = TrackProcessor.InLineNote;
        _recordings.Writer.TryWrite(job);
    }

    internal const string OfflineNote = "Waiting for the internet connection to come back";

    /// <summary>Shows the song as waiting (Queued, with <see cref="OfflineNote"/>) until the connection is back.</summary>
    internal static async Task WaitForConnectionAsync(TrackRecord track, InternetConnection internet, string why, CancellationToken ct)
    {
        AppLog.Warn($"No internet connection: \"{track.OriginalTitle}\" is tried again once it's back ({why})");
        track.Note = OfflineNote;
        track.Status = TrackStatus.Queued; // also what a restart meanwhile resumes from
        try
        {
            await internet.WaitUntilConnectedAsync(ct);
        }
        finally
        {
            track.Note = null;
        }
        AppLog.Info($"The internet connection is back: \"{track.OriginalTitle}\" goes back in the queue");
    }

    /// <summary>
    /// Runs one track's work; a failure marks only that track failed. But if the internet connection is down, the
    /// failure isn't the song's: it waits (Queued, with <see cref="OfflineNote"/>) until the connection is back, then
    /// goes back to its queue through <paramref name="requeue"/>. That holds up this worker, so a lost connection
    /// pauses the queue instead of failing every song in it. Rethrows cancellation on shutdown.
    /// </summary>
    internal static async Task<T?> RunAsync<T>(
        TrackRecord track, Func<Task<T>> work, InternetConnection internet, Action requeue, CancellationToken ct)
    {
        try
        {
            Exception failure;
            try
            {
                return await work();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = ex;
            }

            if (await internet.IsConnectedAsync(ct))
            {
                track.Note = failure.Message;
                track.Status = TrackStatus.Failed;
                AppLog.Error($"Failed: {track.OriginalTitle}", failure);
                return default;
            }

            await WaitForConnectionAsync(track, internet, failure.Message, ct);
            requeue();
            return default;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            track.Status = TrackStatus.Queued; // resume next launch
            throw;
        }
    }

    private void ClearWorkDir()
    {
        foreach (var dir in Directory.EnumerateDirectories(_paths.WorkDir))
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void OnTrackChanged(object? sender, PropertyChangedEventArgs e) => ScheduleSave();

    /// <summary>Saves at most <see cref="SaveDelay"/> after the first unsaved change, even under constant activity.</summary>
    private void ScheduleSave()
    {
        if (_disposed || Interlocked.Exchange(ref _savePending, 1) == 1) return;
        try { _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    private void SaveLibrary()
    {
        Interlocked.Exchange(ref _savePending, 0);
        try
        {
            lock (_gate) JsonFile.Save(_paths.LibraryFile, _tracks);
        }
        catch (Exception ex) // runs on a timer thread: an escaped exception would kill the process
        {
            AppLog.Error("Could not save library", ex);
        }
    }

    private void Report(string status) => StatusChanged?.Invoke(status);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        Task[] running;
        lock (_gate) running = [.. _running];
        try
        {
            await Task.WhenAll(running).WaitAsync(ShutdownWait);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is not TimeoutException) AppLog.Error("A background task failed during shutdown", ex);
        }
        catch (OperationCanceledException) { }
        finally
        {
            await _saveTimer.DisposeAsync();
            SaveLibrary();
            _http.Dispose();
            _internet.Dispose();
            _pollSignal.Dispose();
            _cts.Dispose();
        }
    }
}
