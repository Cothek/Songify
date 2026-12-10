using System.ComponentModel;
using System.Diagnostics;
using Songify.Core.Infrastructure;
using Songify.Core.Spotify;
using Windows.Foundation;
using Windows.Media.Control;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

namespace Songify.Spotify;

/// <summary>
/// Records songs from the Spotify desktop app: finds the song with the app's own search (<see cref="SpotifySearch"/>),
/// opens <c>spotify:track:ID</c> (which plays it from the
/// start, even on Free), captures only Spotify's audio, and uses the Windows media session (what Spotify
/// reports as playing) to tell the song from ads and whatever plays next. The PC's output is muted
/// while recording; Spotify's own volume must stay at 100% because the capture follows it.
/// </summary>
public sealed class SpotifyRecorder : ISpotifyRecorder
{
    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HeldPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StartSettle = TimeSpan.FromSeconds(8);
    /// <summary>A hung Spotify must not keep the PC muted: media-session calls give up after this.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);
    /// <summary>A paused Spotify told to play is playing within about this (else the search goes ahead anyway, logged).</summary>
    private static readonly TimeSpan PlayingWithin = TimeSpan.FromSeconds(3);
    /// <summary>How long to wait for the song: Free plays up to about a minute of ads first.</summary>
    private static readonly TimeSpan PlayTimeout = TimeSpan.FromMinutes(2);
    /// <summary>
    /// A song that is still silent this long after it started plays elsewhere (Spotify Connect) or is muted; songs with
    /// that much digital silence at the start are rare enough.
    /// </summary>
    private static readonly TimeSpan SoundCheckAfter = TimeSpan.FromSeconds(10);
    /// <summary>A link plays its song within about 4 s; Spotify still paused after this gets play pressed.</summary>
    private static readonly TimeSpan NudgeAfter = TimeSpan.FromSeconds(8);
    /// <summary>A song that stops this soon after starting is waited for again (Free plays ads first), not cut.</summary>
    private static readonly TimeSpan FalseStartWithin = TimeSpan.FromSeconds(15);
    /// <summary>Watch for a lost link this long: past <see cref="SpotifyApp.LinkLostWithin"/>, with room for a slow PC.</summary>
    private static readonly TimeSpan LinkWatch = TimeSpan.FromSeconds(30);
    /// <summary>Stop this long after the song should have ended, if Spotify doesn't report anything new.</summary>
    private static readonly TimeSpan EndGrace = TimeSpan.FromSeconds(5);
    private const double LengthToleranceSeconds = 3;
    /// <summary>Input from remote-control tools would otherwise interrupt every attempt forever.</summary>
    private const int MaxInterruptions = 5;

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly MasterMute _mute;
    private GlobalSystemMediaTransportControlsSessionManager? _manager; // guarded by _oneAtATime
    /// <summary>What Spotify showed when Songify paused it after a song (often the ad that follows); see SearchAsync.</summary>
    private string? _pausedOn; // guarded by _oneAtATime

    /// <param name="stateDir">Where to keep the "output muted" marker (survives a crash).</param>
    public SpotifyRecorder(string stateDir) => _mute = new MasterMute(Path.Combine(stateDir, "muted-by-songify.txt"));

    public void RecoverFromCrash() => _mute.RestoreAfterCrash();

    // Both the Microsoft Store and the spotify.com installs register the link; without it, starting Spotify fails.
    public bool IsInstalled
    {
        get
        {
            using var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey("spotify");
            return key is not null;
        }
    }

    public async Task<SpotifyRecording> RecordAsync(
        SpotifySongRequest song, RecordingOptions options, string workDir, Action<RecordingPhase, string?> phase, CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            var match = song.Found;
            var interrupted = false;
            for (var interruptions = 0; ; )
            {
                var pausedMeanwhile = await WaitUntilIdleAsync(options, phase, ct);
                // Interrupted by PC use, or moved back from another device: try again, a few times. A stop because the
                // user paused recording is no failure. It's counted only once the wait shows whether they did: with
                // "only while I'm away", reaching for the pause button stops the recording before the click.
                if (interrupted && !pausedMeanwhile && ++interruptions >= MaxInterruptions)
                    throw new SpotifyRecordingException(SpotifyFailure.Interrupted, "The recording kept getting interrupted.");
                interrupted = false;
                if (match is null)
                {
                    // Once idle: the search brings Spotify to the front.
                    phase(RecordingPhase.Searching, null);
                    await EnsureSpotifyRunningAsync(ct);
                    var (results, maybePrevious) = await SearchAsync(song.Query, ct);
                    match = await song.Choose(results, ct) ?? throw (maybePrevious
                        ? new SpotifyRecordingException(SpotifyFailure.NotResponding, "Spotify may have shown the previous search's results.")
                        : new SpotifyRecordingException(SpotifyFailure.NotFound, "Not found on Spotify."));
                    AppLog.Info($"Found \"{song.Query}\" on Spotify: {match.Track.Artist} - {match.Track.Title} ({match.Score:0.00})");
                    continue; // the search took a while: check again that the PC is idle and no update waits
                }

                phase(RecordingPhase.Recording, null);
                var recorded = await RecordOnceAsync(match.Track, abortOnInput: options.RequiredIdle() is not null, options.Paused, workDir, ct);
                if (recorded is { } done) return new SpotifyRecording(done.Path, match, done.Album, done.AlbumArtist);
                interrupted = true;
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Waits while the PC is in use, an update is held or recording is paused; true if it was paused meanwhile.</summary>
    private static async Task<bool> WaitUntilIdleAsync(RecordingOptions options, Action<RecordingPhase, string?> phase, CancellationToken ct)
    {
        (string? InUse, TimeSpan? Idle, bool Paused)? shown = null;
        var wasPaused = false;
        string? inUse = null;
        Stopwatch? sinceIdleCheck = null;
        while (true)
        {
            if (!options.StillWanted())
                throw new SpotifyRecordingException(SpotifyFailure.TurnedOff, "Recording from Spotify was turned off.");
            var paused = options.Paused();
            wasPaused |= paused;
            var held = options.Held() || paused;
            var required = options.RequiredIdle();
            // Held and paused are checked every HeldPoll, so pausing and resuming show soon; whether the PC is in use
            // only every IdlePoll (it changes slowly).
            if (held || required is null) (inUse, sinceIdleCheck) = (null, null);
            else if (sinceIdleCheck is null || sinceIdleCheck.Elapsed >= IdlePoll)
                (inUse, sinceIdleCheck) = (UserActivity.InUse(required.Value), Stopwatch.StartNew());
            if (!held && inUse is null) return wasPaused;
            // Again when the reason, the idle setting the note names, or paused changes.
            if (shown != (inUse, required, paused)) phase(RecordingPhase.WaitingForIdle, inUse);
            shown = (inUse, required, paused);
            await Task.Delay(HeldPoll, ct);
        }
    }

    /// <summary>
    /// The trimmed recording's path and the album Spotify reported; null when the recording was dropped (the user came
    /// back, or playback had to be moved here) or stopped because recording was paused.
    /// </summary>
    private async Task<(string Path, string? Album, string? AlbumArtist)?> RecordOnceAsync(
        SpotifyTrack track, bool abortOnInput, Func<bool> paused, string workDir, CancellationToken ct)
    {
        if (paused()) return null; // don't start Spotify, or fail on one that doesn't respond, while paused
        string? album = null, albumArtist = null;
        var spotifyPid = await EnsureSpotifyRunningAsync(ct);
        await SpotifyApp.WaitUntilRespondingAsync(ct); // before opening the song's link
        await EnsureManagerAsync(ct);
        // Paused meanwhile (Spotify can be slow to answer): don't take playback from another device the user may be
        // listening on.
        if (paused()) return null;
        await PlayHereAsync(ct); // else the song plays on another device of the account, out of reach
        var inputAtStart = UserActivity.LastInputTick();
        var capturePath = Path.Combine(workDir, "capture.wav");

        float[] envelope;
        int songChange = -1, nextChange = -1;
        // Whether Spotify reported the song's end (another track, an ad, or stopped), not silent past its end or not answering.
        var endReported = false;
        double reportedSeconds = 0;
        using (var capture = await ProcessCapture.StartAsync(spotifyPid, capturePath))
        {
            // Stamp each "now playing" / play-pause change with the capture's clock. Spotify's session
            // outlives this recording, so the handlers are removed again below.
            var lastEvent = 0;
            Session? hooked = null;
            TypedEventHandler<Session, MediaPropertiesChangedEventArgs> onMedia = (_, _) => Volatile.Write(ref lastEvent, capture.Blocks);
            TypedEventHandler<Session, PlaybackInfoChangedEventArgs> onPlayback = (_, _) => Volatile.Write(ref lastEvent, capture.Blocks);
            Session? CurrentSession()
            {
                var session = SpotifySession();
                if (session is not null && !ReferenceEquals(session, hooked))
                {
                    Unhook();
                    session.MediaPropertiesChanged += onMedia;
                    session.PlaybackInfoChanged += onPlayback;
                    hooked = session;
                }
                return session;
            }
            void Unhook()
            {
                if (hooked is null) return;
                hooked.MediaPropertiesChanged -= onMedia;
                hooked.PlaybackInfoChanged -= onPlayback;
                hooked = null;
            }

            try
            {
                using (_mute.Mute())
                {
                    // A link restarts a paused song from its start, but one still playing (say, the song itself,
                    // tried before) just plays on.
                    await TryPauseAsync(CurrentSession(), ct);
                    var link = SpotifyApp.Open(track.Uri);
                    var opened = Stopwatch.StartNew();
                    var openedAt = DateTimeOffset.Now;
                    Stopwatch? playing = null, unread = null;
                    bool soundChecked = false, reopened = false;
                    var nudged = Stopwatch.StartNew();
                    (string? Title, string? Artist) seen = default;

                    while (nextChange < 0)
                    {
                        await Task.Delay(Poll, ct);
                        if (abortOnInput && UserActivity.LastInputTick() != inputAtStart)
                        {
                            await PauseAsync(CurrentSession(), ct);
                            AppLog.Info($"Stopped recording \"{track.Title}\" because the PC is in use; it will be recorded once it's idle again");
                            return null;
                        }
                        if (paused())
                        {
                            await PauseAsync(CurrentSession(), ct);
                            AppLog.Info($"Stopped recording \"{track.Title}\" because recording was paused; it will be recorded once resumed");
                            return null;
                        }

                        var session = CurrentSession();
                        var read = await ReadAsync(session, ct);
                        var now = read ?? new NowPlaying();
                        unread = read is null ? unread ?? Stopwatch.StartNew() : null;
                        var sameSong = SpotifyTrackResolver.IsSameSong(track, now.Title, now.Artist);
                        // A read that failed (Spotify busy) doesn't end the song, unless they keep failing.
                        var ours = read is null && playing is not null && unread!.Elapsed < EndGrace
                                   || now.Playing && sameSong;
                        if (playing is null)
                        {
                            if (ours)
                            {
                                songChange = RecentEvent(Volatile.Read(ref lastEvent), capture.Blocks);
                                playing = Stopwatch.StartNew();
                                // Spotify updates the position only every few seconds: an older one is from before the link.
                                if (now.PositionSeconds > 3 && now.PositionUpdated > openedAt)
                                    AppLog.Info($"Spotify started \"{track.Title}\" {now.PositionSeconds:0} s in");
                            }
                            else if (opened.Elapsed < LinkWatch && link.Failed())
                                throw new SpotifyRecordingException(SpotifyFailure.NotResponding, "Spotify didn't respond to the song's link.");
                            else if (opened.Elapsed > PlayTimeout)
                            {
                                await PauseAsync(session, ct);
                                throw new SpotifyRecordingException(SpotifyFailure.DidNotPlay, seen.Title is null
                                    ? "Spotify didn't play the song. Check that Spotify is signed in."
                                    : $"Spotify played \"{seen.Title}\" by {seen.Artist} instead of the song (Free accounts have a daily limit on choosing songs).");
                            }
                            else if (read is { Playing: false } && opened.Elapsed > NudgeAfter && nudged.Elapsed > NudgeAfter
                                     && !(sameSong && now.PositionSeconds > 1))
                            {
                                // Spotify Free stays paused on an ad it had queued (the last song's pause stopped it
                                // there): the link doesn't start it. Played, the ads run and the song follows. Not the
                                // song itself paused partway (a retry): a slow link restarts it from its start.
                                // Muted, so also fine when the user paused it meanwhile.
                                nudged.Restart();
                                await TryPlayAsync(session, ct);
                            }
                            // Not the song itself, shown but not playing: the note would say Spotify played it instead.
                            if (now.Title is not null && !sameSong) seen = (now.Title, now.Artist);
                            continue;
                        }

                        // A capture that failed is reported below, as its own failure.
                        if (!soundChecked && playing.Elapsed > SoundCheckAfter && capture.Failure is null && capture.Blocks > songChange)
                        {
                            soundChecked = true;
                            if (capture.SilentSince(songChange))
                            {
                                await PauseAsync(session, ct);
                                // Another device took playback after the check before the link: back here, record it again now.
                                if (await PlayHereAsync(ct)) return null;
                                // Plays here (or Spotify's labels can't be read): this song is silent, or Spotify is muted.
                                throw new SpotifyRecordingException(SpotifyFailure.WrongLength,
                                    $"No sound reached this PC in the song's first {SoundCheckAfter.TotalSeconds:0} s. Check that Spotify isn't muted.");
                            }
                        }

                        if (ours)
                        {
                            reportedSeconds = ReportedLength.Update(reportedSeconds, now.EndSeconds, now.PositionSeconds);
                            album ??= now.Album;
                            albumArtist ??= now.AlbumArtist;
                        }
                        var expected = reportedSeconds > 0 ? reportedSeconds : track.DurationSeconds ?? 0;
                        if (!ours && !reopened && playing.Elapsed < FalseStartWithin)
                        {
                            // Spotify stopped the song it just started (seen once, 4 s in; Free may play ads first).
                            // Opened again, it starts over from its start, once any ads ran.
                            AppLog.Info($"Spotify stopped \"{track.Title}\" {playing.Elapsed.TotalSeconds:0} s in; opening it again");
                            reopened = true;
                            await TryPauseAsync(session, ct);
                            link = SpotifyApp.Open(track.Uri);
                            opened.Restart();
                            openedAt = DateTimeOffset.Now;
                            nudged.Restart();
                            playing = null;
                            soundChecked = false;
                            continue;
                        }
                        if (!ours)
                        {
                            nextChange = RecentEvent(Volatile.Read(ref lastEvent), capture.Blocks); // the next track, an ad, or stopped
                            endReported = read is not null;
                            if (expected > 0 && playing.Elapsed.TotalSeconds < expected - LengthToleranceSeconds)
                                AppLog.Info(read is null
                                    ? $"Spotify stopped answering {playing.Elapsed:m\\:ss} into \"{track.Title}\""
                                    : $"Spotify reported \"{now.Title ?? "nothing"}\" ({(now.Playing ? "playing" : "not playing")}) {playing.Elapsed:m\\:ss} into \"{track.Title}\"");
                        }
                        else if (expected > 0 && playing.Elapsed.TotalSeconds > expected + EndGrace.TotalSeconds)
                            nextChange = capture.Blocks;
                    }
                    await TryPauseAsync(CurrentSession(), ct); // don't let Spotify's autoplay keep going
                    envelope = capture.Stop();
                    await RememberPausedOnAsync(ct); // often the ad that follows (see SearchAsync)
                }
            }
            finally
            {
                Unhook();
            }
            if (capture.Failure is { } failure)
                throw new SpotifyRecordingException(SpotifyFailure.WrongLength, $"The recording failed: {failure}.");
        }

        double? expectedLength = reportedSeconds > 0 ? reportedSeconds : track.DurationSeconds;
        // The song's silent ending is kept only up to where Spotify reported its end: sound that stopped while Spotify
        // still showed the song (a stall, cut at the time limit) must fail the length check, not be padded with silence.
        var songBlocks = endReported ? (int)Math.Round((expectedLength ?? 0) * 1000 / RecordingCutter.BlockMs) : 0;
        var song = RecordingCutter.FindSong(envelope, songChange, Math.Max(nextChange, songChange), songBlocks);
        if (song is not { } cut)
            throw new SpotifyRecordingException(SpotifyFailure.WrongLength, "The recording was silent. Keep Spotify's volume at 100% and don't mute it.");

        var recorded = TimeSpan.FromMilliseconds((cut.End - cut.Start) * RecordingCutter.BlockMs);
        if (expectedLength is double secs && Math.Abs(recorded.TotalSeconds - secs) > LengthToleranceSeconds)
            throw new SpotifyRecordingException(SpotifyFailure.WrongLength,
                $"Recorded {recorded:m\\:ss} but the song is {TimeSpan.FromSeconds(secs):m\\:ss} long.");

        var output = Path.Combine(workDir, "spotify.wav");
        ProcessCapture.Extract(capturePath, cut.Start, cut.End, output);
        File.Delete(capturePath);
        AppLog.Info($"Recorded \"{track.Title}\" from Spotify ({recorded:m\\:ss})");
        return (output, album, albumArtist);
    }

    /// <summary>
    /// The block of the change the poll just noticed. Spotify's event normally arrives just before; if none
    /// did (the session appeared after it), assume the change happened one poll ago.
    /// </summary>
    private static int RecentEvent(int lastEvent, int now)
    {
        var maxAge = (int)(TimeSpan.FromSeconds(1).TotalMilliseconds / RecordingCutter.BlockMs);
        var onePoll = (int)(Poll.TotalMilliseconds / RecordingCutter.BlockMs);
        return lastEvent >= now - maxAge ? Math.Min(lastEvent, now) : Math.Max(0, now - onePoll);
    }

    private readonly record struct NowPlaying(string? Title, string? Artist, string? Album, string? AlbumArtist, bool Playing,
        double EndSeconds, double PositionSeconds, DateTimeOffset PositionUpdated);

    /// <summary>What Spotify reports: nothing when the session is gone (Spotify quit), null when it didn't answer.</summary>
    private static async Task<NowPlaying?> ReadAsync(Session? session, CancellationToken ct)
    {
        if (session is null) return new NowPlaying(); // nothing playing (not null: that's "didn't answer")
        try
        {
            var media = await session.TryGetMediaPropertiesAsync().AsTask(ct).WaitAsync(CallTimeout, ct);
            var playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var timeline = session.GetTimelineProperties();
            return new NowPlaying(Blank(media.Title), Blank(media.Artist), Blank(media.AlbumTitle), Blank(media.AlbumArtist), playing,
                timeline.EndTime.TotalSeconds, timeline.Position.TotalSeconds, timeline.LastUpdatedTime);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Searches Spotify (<see cref="SpotifySearch.SearchAsync"/>). Spotify Free paused on an ad ignores search links until
    /// the ad plays, and Songify pauses Spotify after each song, often on the ad that follows: then every search failed,
    /// each time it was tried again. So while Spotify still shows what Songify paused it on, it plays during the search,
    /// muted, and is paused again after. Spotify Connect can show another device's playback here (the user may have
    /// picked it up on their phone, and paused it there): that's first moved here, as the recording would anyway, so
    /// it isn't heard there. Not on a Spotify whose search box can't be found: its searches only settle while paused.
    /// </summary>
    private async Task<(IReadOnlyList<SpotifySearchResult> Results, bool MaybePrevious)> SearchAsync(string query, CancellationToken ct)
    {
        await EnsureManagerAsync(ct);
        if (_pausedOn is null || SpotifySearch.SearchBoxMissing
            || await ReadAsync(SpotifySession(), ct) is not { Playing: false } read || read.Title != _pausedOn)
            return await SpotifySearch.SearchAsync(query, ct);

        using (_mute.Mute())
        {
            try
            {
                await PlayHereAsync(ct);
                await TryPlayAsync(SpotifySession(), ct);
                var waited = Stopwatch.StartNew();
                while (await ReadAsync(SpotifySession(), ct) is not { Playing: true })
                {
                    if (waited.Elapsed > PlayingWithin)
                    {
                        AppLog.Info($"Spotify didn't play \"{_pausedOn}\" (where it was paused) before searching for \"{query}\"");
                        break;
                    }
                    await Task.Delay(Poll, ct);
                }
                try
                {
                    return await SpotifySearch.SearchAsync(query, ct);
                }
                catch (SpotifyRecordingException ex) when (ex.Failure == SpotifyFailure.NotResponding && SpotifyApp.MainProcessId() is not null)
                {
                    // Seen once: the first search after the ad played again was ignored too, the next one taken.
                    AppLog.Info($"Searching Spotify for \"{query}\" again: it was paused, maybe on an ad, and didn't take the search");
                    return await SpotifySearch.SearchAsync(query, ct);
                }
            }
            finally
            {
                // Also when closing, and checked: it mustn't be heard once unmuted (a slow play can land after the pause).
                for (var tries = 0; ; tries++)
                {
                    await PauseAsync(SpotifySession(), CancellationToken.None);
                    if (await ReadAsync(SpotifySession(), CancellationToken.None) is not { Playing: true }) break;
                    if (tries == 2)
                    {
                        AppLog.Warn("Spotify kept playing after Songify paused it following a search");
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);
                }
            }
        }
    }

    /// <summary>Pauses Spotify where Songify stops using it, and remembers on what (see <see cref="SearchAsync"/>).</summary>
    private async Task PauseAsync(Session? session, CancellationToken ct)
    {
        await TryPauseAsync(session, ct);
        await RememberPausedOnAsync(ct);
    }

    private async Task RememberPausedOnAsync(CancellationToken ct) => _pausedOn = (await ReadAsync(SpotifySession(), ct))?.Title;

    private async Task EnsureManagerAsync(CancellationToken ct) =>
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(ct).WaitAsync(CallTimeout, ct);

    private Session? SpotifySession() => _manager?.GetSessions().FirstOrDefault(s =>
        s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Moves Spotify's playback here from another device of the account, muted and paused: Spotify Connect keeps
    /// playing whatever played there. Whether it was moved.
    /// </summary>
    private async Task<bool> PlayHereAsync(CancellationToken ct)
    {
        using (_mute.Mute())
        {
            if (await SpotifyDevice.PlayHereAsync(ct) is null) return false;
            await TryPauseAsync(SpotifySession(), ct);
            return true;
        }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static Task TryPauseAsync(Session? session, CancellationToken ct) => TryAsync(session, s => s.TryPauseAsync(), ct);

    private static Task TryPlayAsync(Session? session, CancellationToken ct) => TryAsync(session, s => s.TryPlayAsync(), ct);

    private static async Task TryAsync(Session? session, Func<Session, IAsyncOperation<bool>> call, CancellationToken ct)
    {
        if (session is null) return;
        try { await call(session).AsTask(ct).WaitAsync(CallTimeout, ct); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or TimeoutException) { }
    }

    /// <summary>The main Spotify process's ID (the first started; the rest are its helpers), starting the app if needed.</summary>
    private static async Task<int> EnsureSpotifyRunningAsync(CancellationToken ct)
    {
        if (SpotifyApp.MainProcessId() is { } running) return running;

        AppLog.Info("Starting Spotify to record");
        try
        {
            SpotifyApp.Open("spotify:");
        }
        catch (Win32Exception)
        {
            throw new SpotifyRecordingException(SpotifyFailure.Unavailable,
                "The Spotify app isn't installed. Install it from the Microsoft Store or spotify.com and sign in.");
        }

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < StartTimeout)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            if (SpotifyApp.MainProcessId() is { } started)
            {
                await Task.Delay(StartSettle, ct); // signing in and loading
                return started;
            }
        }
        throw new SpotifyRecordingException(SpotifyFailure.NotResponding, "Spotify didn't start.");
    }
}
