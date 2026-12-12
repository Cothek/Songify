namespace Songify.Core.Models;

/// <summary>
/// User settings. Treated as an immutable snapshot once handed to the service:
/// the UI applies edits through <c>SongifyService.UpdateSettings</c>.
/// </summary>
public sealed class AppSettings
{
    /// <summary>The music folder: songs go here when the user moves them to the library ("Move to library").</summary>
    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Songify");

    /// <summary>Where new songs are saved, recorded or downloaded, until the user moves them to <see cref="OutputFolder"/>.</summary>
    public string RecordingFolder { get; set; } = DefaultRecordingFolder;

    public static readonly string DefaultRecordingFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Songify recordings");

    public AudioFormat Format { get; set; } = AudioFormat.Mp3;
    public int BitrateKbps { get; set; } = 320;

    /// <summary>Tokens: {artist}, {title}, {album}, {year}, {id}.</summary>
    public string FileNameTemplate { get; set; } = "{artist} - {title}";

    public List<string> Playlists { get; set; } = [];

    /// <summary>Playlist names by link, as YouTube last reported them; shown instead of the link.</summary>
    public Dictionary<string, string> PlaylistTitles { get; set; } = [];

    public bool MonitoringEnabled { get; set; } = true;
    public int PollIntervalMinutes { get; set; } = 10;

    /// <summary>Use the YouTube video's own audio when neither Spotify nor YouTube Music has the song.</summary>
    public bool AllowVideoFallback { get; set; } = true;

    /// <summary>
    /// Record songs from the Spotify desktop app first; songs Spotify doesn't have come from YouTube Music.
    /// It plays songs in real time, mutes the PC while recording, and breaks Spotify's terms.
    /// Turning the default on doesn't change saved settings: earlier versions saved "off" as the default.
    /// </summary>
    public bool RecordFromSpotify { get; set; } = true;

    /// <summary>Record only when nobody has used the PC for <see cref="SpotifyIdleMinutes"/> and no other app is playing sound.</summary>
    public bool SpotifyOnlyWhenIdle { get; set; } = true;

    public int SpotifyIdleMinutes { get; set; } = 5;

    /// <summary>
    /// The user paused Spotify recording (main window): songs wait for it, and one being recorded stops and is recorded
    /// again once resumed. Kept across restarts.
    /// </summary>
    public bool SpotifyRecordingPaused { get; set; }

    /// <summary>Minimum match score (0..1) to accept a YouTube Music candidate.</summary>
    public double MinMatchScore { get; set; } = 0.70;

    public int MaxParallelDownloads { get; set; } = 2;

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Ask GitHub for a newer Songify twice a day; installing always waits for the user's click.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public DateTimeOffset? LastToolUpdateCheck { get; set; }

    /// <summary>Volume levelling: the folder last levelled (null: the save folder) and whether its subfolders count.</summary>
    public string? LevelFolder { get; set; }
    public bool LevelIncludeSubfolders { get; set; } = true;

    /// <summary>Save levelled copies (in <see cref="LevelCopiesFolder"/>) instead of changing the files themselves.</summary>
    public bool LevelSaveCopies { get; set; } = true;

    /// <summary>Null: "&lt;folder&gt; (levelled)" next to the levelled folder.</summary>
    public string? LevelCopiesFolder { get; set; }

    /// <summary>Bring each song to <see cref="LevelTargetLufs"/> as it's saved (copied AAC and Vorbis audio can't be).</summary>
    public bool LevelOnSave { get; set; } = true;

    /// <summary>The loudness songs are brought to, in LUFS: as they're saved, and by "Level volume".</summary>
    public double LevelTargetLufs { get; set; } = DefaultLevelTarget;

    public const double DefaultLevelTarget = -14;

    /// <summary>
    /// Resets values a hand-edited file can make invalid (enums also load from bare numbers).
    /// Returns this for chaining after load.
    /// </summary>
    public AppSettings Sanitize()
    {
        var defaults = new AppSettings();
        Playlists ??= [];
        PlaylistTitles ??= [];
        if (string.IsNullOrWhiteSpace(RecordingFolder) || !Path.IsPathFullyQualified(RecordingFolder)) RecordingFolder = DefaultRecordingFolder;
        if (!Enum.IsDefined(Format)) Format = defaults.Format;
        if (!Enum.IsDefined(Theme)) Theme = defaults.Theme;
        if (SpotifyIdleMinutes < 1) SpotifyIdleMinutes = defaults.SpotifyIdleMinutes;
        if (LevelTargetLufs is < -30 or > -5 || double.IsNaN(LevelTargetLufs)) LevelTargetLufs = DefaultLevelTarget;
        return this;
    }

    /// <summary>Sets the playlist links, forgetting the names of playlists that are no longer in the list.</summary>
    public void SetPlaylists(IEnumerable<string> urls)
    {
        Playlists = [.. urls];
        foreach (var removed in PlaylistTitles.Keys.Except(Playlists).ToList()) PlaylistTitles.Remove(removed);
    }

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.Playlists = [.. Playlists];
        copy.PlaylistTitles = new(PlaylistTitles);
        return copy;
    }
}
