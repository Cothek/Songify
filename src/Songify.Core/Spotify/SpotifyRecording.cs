namespace Songify.Core.Spotify;

/// <summary>A Spotify track, with the details Spotify's public track page gives (not the album: the app reports it while playing).</summary>
public sealed record SpotifyTrack(
    string Id, string Title, IReadOnlyList<string> Artists, int? Year, int? DurationSeconds, string? CoverUrl)
{
    public string Uri => $"spotify:track:{Id}";
    public static string Url(string id) => $"https://open.spotify.com/track/{id}";

    /// <summary>All artists, as Spotify lists them ("Daft Punk, Pharrell Williams, Nile Rodgers").</summary>
    public string Artist => string.Join(", ", Artists);
    public string LeadArtist => Artists.Count > 0 ? Artists[0] : "";
}

/// <summary>One song in the Spotify app's search results, in the order Spotify ranks them.</summary>
public sealed record SpotifySearchResult(string Id, string Title, IReadOnlyList<string> Artists);

/// <summary>
/// The song to record. The recorder searches the Spotify app for <paramref name="Query"/> once the PC is idle (the
/// search brings Spotify to the front) and lets <paramref name="Choose"/> pick from the results; null means Spotify
/// doesn't have it. <paramref name="Found"/>: already chosen by an earlier attempt, so no search.
/// </summary>
public sealed record SpotifySongRequest(
    string Query,
    Func<IReadOnlyList<SpotifySearchResult>, CancellationToken, Task<SpotifyMatch?>> Choose,
    SpotifyMatch? Found = null);

/// <summary>A recording trimmed to the song, the track it is, and the album Spotify reported while playing it.</summary>
public sealed record SpotifyRecording(string Path, SpotifyMatch Match, string? Album, string? AlbumArtist);

public enum RecordingPhase
{
    /// <summary>Waiting until nobody is using the PC (see <see cref="RecordingOptions.RequiredIdle"/>).</summary>
    WaitingForIdle,
    /// <summary>Searching the Spotify app for the song.</summary>
    Searching,
    Recording,
}

/// <summary>Read while the recorder waits, so settings changed in the meantime apply.</summary>
/// <param name="RequiredIdle">
/// Record only after this long without keyboard/mouse input and with no other app playing sound;
/// a recording the user interrupts is discarded and retried. Null: record right away.
/// </param>
/// <param name="StillWanted">False once the user turned Spotify recording off or removed the song: the recorder gives up (<see cref="SpotifyFailure.TurnedOff"/>).</param>
/// <param name="Held">True while an update waits to restart Songify: don't start recording (keep waiting).</param>
/// <param name="Paused">
/// True while the user paused recording: don't start recording, and stop one under way (it's recorded again from its
/// start once resumed).
/// </param>
public sealed record RecordingOptions(Func<TimeSpan?> RequiredIdle, Func<bool> StillWanted, Func<bool> Held, Func<bool> Paused);

public enum SpotifyFailure
{
    /// <summary>The Spotify app isn't installed.</summary>
    Unavailable,
    /// <summary>
    /// Spotify didn't start, hung, didn't take a link (it said it wasn't responding), or its search didn't show this
    /// song's results in time. Worth retrying later; other songs would fail the same way meanwhile.
    /// </summary>
    NotResponding,
    /// <summary>
    /// Spotify plays on another device of the account (Spotify Connect) and couldn't be moved to this PC. Retried like
    /// <see cref="NotResponding"/>: other songs would fail the same way meanwhile.
    /// </summary>
    PlaysElsewhere,
    /// <summary>Spotify's search has no song that matches.</summary>
    NotFound,
    /// <summary>Spotify played something else or nothing (e.g. the Free daily limit). Worth retrying later.</summary>
    DidNotPlay,
    /// <summary>Keyboard or mouse use kept stopping the recording. Worth retrying later; other songs aren't affected.</summary>
    Interrupted,
    /// <summary>The recording is unusable: wrong length (skipped, stalled), silent, or glitched.</summary>
    WrongLength,
    /// <summary>Spotify recording was turned off while the song waited to be recorded.</summary>
    TurnedOff,
}

public sealed class SpotifyRecordingException(SpotifyFailure failure, string message) : Exception(message)
{
    public SpotifyFailure Failure { get; } = failure;
}

/// <summary>Finds a song in the Spotify desktop app, plays it and records it. Implemented in Songify.Spotify.</summary>
public interface ISpotifyRecorder
{
    /// <summary>Undoes what a recording cut short by a crash left behind (the muted sound output). Call once at startup.</summary>
    void RecoverFromCrash();

    /// <summary>Whether the Spotify desktop app is installed (it registers the spotify: link Songify opens songs with).</summary>
    bool IsInstalled { get; }

    /// <summary>
    /// Finds the song (see <see cref="SpotifySongRequest"/>) and records it into a WAV file in <paramref name="workDir"/>,
    /// trimmed to the song. Recordings run one at a time. Throws <see cref="SpotifyRecordingException"/>.
    /// <paramref name="phase"/> reports what it does; while <see cref="RecordingPhase.WaitingForIdle"/> also why the PC
    /// isn't idle yet, to follow "because" ("this PC was used 2 min ago"), again whenever that changes. Null: held
    /// or paused (<see cref="RecordingOptions.Held"/>, <see cref="RecordingOptions.Paused"/>).
    /// </summary>
    Task<SpotifyRecording> RecordAsync(
        SpotifySongRequest song, RecordingOptions options, string workDir, Action<RecordingPhase, string?> phase, CancellationToken ct);
}
