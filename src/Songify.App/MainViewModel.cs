using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Songify.Core.Audio;
using Songify.Core.Infrastructure;
using Songify.Core.Models;
using Songify.Core.Processing;
using Songify.Core.YouTube;

namespace Songify.App;

public enum TrackFilter { All, NotInLibrary, Review, Failed, Pending }

/// <summary>A combo box choice. ToString is what screen readers announce for the item.</summary>
public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxLogLines = 500;
    private static readonly string DefaultTemplate = new AppSettings().FileNameTemplate;

    private readonly SongifyService _service;
    private readonly ThemeSwitcher _themes;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _refreshTimer;
    private bool _loading;

    public ObservableCollection<TrackRecord> Tracks { get; } = [];
    public ICollectionView TracksView { get; }
    /// <summary>The sidebar's list: "All songs" first, then each playlist.</summary>
    public ObservableCollection<PlaylistItem> Playlists { get; } = [];
    private readonly PlaylistItem _allSongs = new(null, "All songs");
    public ObservableCollection<string> LogLines { get; } = [];
    public IReadOnlyList<Choice<AudioFormat>> Formats { get; } =
        [.. Enum.GetValues<AudioFormat>().OrderBy(f => f != AudioFormat.Original).Select(f => new Choice<AudioFormat>(f, f.DisplayName()))];
    public IReadOnlyList<int> Bitrates { get; } = AudioFormatInfo.Bitrates;
    public IReadOnlyList<int> PollIntervals { get; } = [5, 10, 15, 30, 60];
    public IReadOnlyList<int> IdleMinuteOptions { get; } = [2, 5, 10, 15, 30];
    public IReadOnlyList<Choice<double>> LevelTargets => LevelVolumeViewModel.TargetChoices;
    public IReadOnlyList<Choice<AppTheme>> ThemeOptions { get; } =
    [
        new(AppTheme.System, "Match Windows"),
        new(AppTheme.Light, "Light"),
        new(AppTheme.Dark, "Dark"),
    ];

    [ObservableProperty] private string _newPlaylistUrl = "";
    [ObservableProperty] private string? _playlistError;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPlaylistInput))] private bool _isAddingPlaylist;
    [ObservableProperty] private PlaylistItem? _selectedPlaylist;
    [ObservableProperty] private string _outputFolder = "";
    [ObservableProperty] private string? _outputFolderError;
    [ObservableProperty] private string _recordingFolder = "";
    [ObservableProperty] private string? _recordingFolderError;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBitrate), nameof(FormatHint), nameof(SavingSummary))]
    private AudioFormat _selectedFormat;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SavingSummary))] private int _bitrate;
    [ObservableProperty] private string _fileNameTemplate = "";
    [ObservableProperty] private bool _monitoringEnabled;
    [ObservableProperty] private int _pollIntervalMinutes;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SourcesSummary), nameof(SourcesSummarySpoken))] private bool _allowVideoFallback;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SavingSummary))] private bool _levelOnSave;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SavingSummary))]
    private Choice<double> _levelTarget = LevelVolumeViewModel.TargetChoices[0];
    private bool _recordFromSpotify;
    [ObservableProperty] private bool _spotifyOnlyWhenIdle;
    [ObservableProperty] private int _spotifyIdleMinutes;
    [ObservableProperty] private AppTheme _theme;
    [ObservableProperty] private bool _checkForUpdates;
    [ObservableProperty] private string _statusText = "Starting…";
    [ObservableProperty] private TrackFilter _filter = TrackFilter.All;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _savedCount;
    [ObservableProperty] private int _notInLibraryCount;
    [ObservableProperty] private int _reviewCount;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetrySelectedCommand), nameof(MarkCheckedCommand), nameof(RedoCommand), nameof(RedoFromYouTubeMusicCommand),
        nameof(RemoveSongsCommand), nameof(MoveToLibraryCommand))]
    private IReadOnlyList<TrackRecord> _selectedTracks = [];

    public bool ShowBitrate => SelectedFormat.UsesBitrate();

    /// <summary>The Format setting's description, also read by screen readers as the box's help text.</summary>
    public string FormatHint =>
        SelectedFormat == AudioFormat.Original
            ? "Keeps the audio as it arrives: usually Opus from YouTube"
              + (RecordFromSpotify ? $", Ogg Vorbis {AudioEncoder.SpotifyFreeKbps} kbps from Spotify" : "")
              + ". No quality loss and the smallest files, but some car stereos and iTunes can't play them."
        : SelectedFormat.IsLossless()
            ? "No further quality loss, but files are 5–10 times larger and can't sound better than the source."
            : "Converting loses a little quality. Sources are about 160 kbps, so above 256 kbps mostly adds size.";

    /// <summary>Shown under the Spotify option when it's on but the Spotify app isn't installed.</summary>
    public string? SpotifyMissingNote => RecordFromSpotify && _service.SpotifyMissing
        ? "The Spotify app isn't installed, so songs come from YouTube Music. Install it from the Microsoft Store or spotify.com and sign in."
        : null;

    /// <summary>
    /// Record songs from the Spotify app first. Turning it on asks first (<see cref="ConfirmSpotifyRecording"/>);
    /// a "no" leaves it off and puts the switch back, without saving or showing it on in between.
    /// </summary>
    public bool RecordFromSpotify
    {
        get => _recordFromSpotify;
        set
        {
            if (value == _recordFromSpotify) return;
            if (value && !_loading && ConfirmSpotifyRecording?.Invoke() == false)
            {
                _dispatcher.BeginInvoke(() => OnPropertyChanged()); // after the click that turned it on has finished
                return;
            }
            SetProperty(ref _recordFromSpotify, value);
            if (value && !_loading) SpotifyRecordingPaused = false; // turned on to record: not still paused from before
            OnPropertyChanged(nameof(FormatHint));
            OnPropertyChanged(nameof(SpotifyMissingNote));
            OnPropertyChanged(nameof(SourcesSummary));
            OnPropertyChanged(nameof(SourcesSummarySpoken));
            OnPropertyChanged(nameof(CanPauseRecording));
            RedoFromYouTubeMusicCommand.NotifyCanExecuteChanged();
            PushSettings();
        }
    }

    /// <summary>The Pause/Resume recording button shows while Songify records from Spotify.</summary>
    public bool CanPauseRecording => RecordFromSpotify && !_service.SpotifyMissing;

    /// <summary>
    /// The user paused Spotify recording: the song being recorded stops (it's recorded again later) and none starts
    /// until resumed. New songs wait too (they're looked up in Spotify first); only ones headed to YouTube still download.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PauseRecordingLabel), nameof(PauseRecordingTip),
         nameof(SourcesSummary), nameof(SourcesSummarySpoken))]
    private bool _spotifyRecordingPaused;

    public string PauseRecordingLabel => SpotifyRecordingPaused ? "Resume recording" : "Pause recording";
    public string PauseRecordingTip => SpotifyRecordingPaused
        ? "Resume recording from Spotify"
        : "Pause recording from Spotify. A song being recorded is recorded again when you resume.";

    partial void OnSpotifyRecordingPausedChanged(bool value) => PushSettings();

    [RelayCommand]
    private void TogglePauseRecording() => SpotifyRecordingPaused = !SpotifyRecordingPaused;

    /// <summary>The sidebar's one-line account of how songs are saved, e.g. "MP3 320 kbps · −14 LUFS".</summary>
    public string SavingSummary =>
        (SelectedFormat.UsesBitrate() ? AudioEncoder.KbpsLabel(SelectedFormat.ShortName(), Bitrate) : SelectedFormat.ShortName())
        + (LevelOnSave ? $" · {LevelTarget.Value:0;−0} LUFS" : "");

    /// <summary>Shown over the empty song list: no playlists yet, or no songs (from the selected playlist) yet.</summary>
    public string? EmptyListText =>
        TotalCount > 0 ? null
        : HasNoPlaylists ? "Songs from your playlists show up here. Add a playlist link on the left to start."
        : SelectedPlaylist?.Url is null ? "No songs yet. Songify adds them as it checks your playlists."
        : "No songs from this playlist yet. Songify adds them as it checks the playlist.";

    /// <summary>Where songs come from, in the order they're tried: "Spotify → YouTube Music → the video".</summary>
    public string SourcesSummary => string.Join(" → ", SourceNames());
    public string SourcesSummarySpoken => "From " + string.Join(", then ", SourceNames());

    private IEnumerable<string> SourceNames()
    {
        if (RecordFromSpotify) yield return _service.SpotifyMissing ? "Spotify (not installed)" : SpotifyRecordingPaused ? "Spotify (paused)" : "Spotify";
        yield return "YouTube Music";
        if (AllowVideoFallback) yield return "the video";
    }

    public bool HasNoPlaylists => Playlists.Count <= 1; // "All songs" is always there
    public bool ShowPlaylistInput => IsAddingPlaylist || HasNoPlaylists;

    /// <summary>Asks before Spotify recording is turned on (set by the Settings window); false keeps it off.</summary>
    public Func<bool>? ConfirmSpotifyRecording { get; set; }

    public UpdateViewModel Update { get; }
    /// <param name="exitForUpdate">Closes Songify once the downloaded update has taken over (see UpdateViewModel).</param>
    public MainViewModel(SongifyService service, ThemeSwitcher themes, Dispatcher dispatcher, Action exitForUpdate)
    {
        _service = service;
        _themes = themes;
        _dispatcher = dispatcher;
        Update = new UpdateViewModel(service, exitForUpdate, dispatcher);
        Update.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(UpdateViewModel.Stage)) return;
            EditSongCommand.NotifyCanExecuteChanged();
            LevelVolumeCommand.NotifyCanExecuteChanged();
        };

        _loading = true;
        var s = service.Settings;
        OutputFolder = s.OutputFolder;
        RecordingFolder = s.RecordingFolder;
        SelectedFormat = s.Format;
        Bitrate = s.BitrateKbps;
        FileNameTemplate = s.FileNameTemplate;
        MonitoringEnabled = s.MonitoringEnabled;
        PollIntervalMinutes = s.PollIntervalMinutes;
        AllowVideoFallback = s.AllowVideoFallback;
        LevelOnSave = s.LevelOnSave;
        LevelTarget = LevelVolumeViewModel.TargetFor(s.LevelTargetLufs);
        RecordFromSpotify = s.RecordFromSpotify;
        SpotifyOnlyWhenIdle = s.SpotifyOnlyWhenIdle;
        SpotifyRecordingPaused = s.SpotifyRecordingPaused;
        // A hand-edited value outside the list would leave the box blank: show the nearest choice.
        SpotifyIdleMinutes = IdleMinuteOptions.MinBy(m => Math.Abs(m - s.SpotifyIdleMinutes));
        Theme = s.Theme;
        CheckForUpdates = s.CheckForUpdates;
        Playlists.Add(_allSongs);
        foreach (var url in s.Playlists)
            Playlists.Add(new PlaylistItem(url, s.PlaylistTitles.GetValueOrDefault(url) ?? PlaylistItem.NameFromUrl(url)));
        _loading = false;
        // A hand-edited target shows as the nearest choice: save at what's shown.
        if (LevelTarget.Value != s.LevelTargetLufs) service.UpdateSettings(x => x.LevelTargetLufs = LevelTarget.Value);

        foreach (var track in service.GetTracks()) AddTrack(track);
        TracksView = CollectionViewSource.GetDefaultView(Tracks);
        TracksView.Filter = o => o is TrackRecord t && _service.IsListed(t) && InSelectedPlaylist(t) && Matches(t, Filter);
        SelectedPlaylist = _allSongs;
        Playlists.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoPlaylists));
            OnPropertyChanged(nameof(ShowPlaylistInput));
        };

        // Track changes arrive from worker threads; batch UI refreshes.
        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Refresh(), dispatcher);
        _refreshTimer.Stop();
        RecountNow();

        service.TrackAdded += t => _dispatcher.BeginInvoke(() => { AddTrack(t); ScheduleRefresh(); });
        service.StatusChanged += text => _dispatcher.BeginInvoke(() => StatusText = text);
        service.PlaylistTitleChanged += (url, title) => _dispatcher.BeginInvoke(() =>
        {
            if (Playlists.FirstOrDefault(p => p.Url == url) is { } playlist) playlist.Name = title;
        });
        AppLog.Line += line => _dispatcher.BeginInvoke(() =>
        {
            LogLines.Add(line);
            while (LogLines.Count > MaxLogLines) LogLines.RemoveAt(0);
        });
    }

    private void AddTrack(TrackRecord track)
    {
        Tracks.Insert(0, track); // newest first
        track.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TrackRecord.Status) or nameof(TrackRecord.NeedsReview) or nameof(TrackRecord.InRecordingFolder))
                _dispatcher.BeginInvoke(ScheduleRefresh);
            else if (e.PropertyName is nameof(TrackRecord.PlaylistUrl)) // moved to another playlist when its own was removed
                _dispatcher.BeginInvoke(() => { _listChanged = true; ScheduleRefresh(); });
        };
    }

    private bool _listChanged;

    private void ScheduleRefresh()
    {
        if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
    }

    private void Refresh()
    {
        _refreshTimer.Stop();
        RecountNow();
        if (Filter != TrackFilter.All || _listChanged) TracksView.Refresh();
        _listChanged = false;
        RetrySelectedCommand.NotifyCanExecuteChanged();
        MarkCheckedCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        RedoFromYouTubeMusicCommand.NotifyCanExecuteChanged();
        RemoveSongsCommand.NotifyCanExecuteChanged();
        MoveToLibraryCommand.NotifyCanExecuteChanged();
        EditSongCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Shows the list again after songs left it (removed, or their playlist was).</summary>
    private void RefreshList()
    {
        RecountNow();
        TracksView.Refresh();
    }

    private void RecountNow()
    {
        // Removed songs, and those of removed playlists, aren't counted anywhere. The filter tabs count the selected
        // playlist's songs; the status bar's "saved" counts them all.
        var listed = Tracks.Where(_service.IsListed).ToList();
        var shown = listed.Where(InSelectedPlaylist).ToList();
        TotalCount = shown.Count;
        SavedCount = listed.Count(t => t.Status == TrackStatus.Done);
        NotInLibraryCount = shown.Count(t => Matches(t, TrackFilter.NotInLibrary));
        ReviewCount = shown.Count(t => Matches(t, TrackFilter.Review));
        FailedCount = shown.Count(t => Matches(t, TrackFilter.Failed));
        PendingCount = shown.Count(t => Matches(t, TrackFilter.Pending));
        OnPropertyChanged(nameof(EmptyListText)); // also depends on whether there are songs at all

        var byPlaylist = listed.ToLookup(t => t.PlaylistUrl ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var playlist in Playlists)
            playlist.Details = Describe(playlist.Url is { } url ? [.. byPlaylist[url]] : listed);
    }

    /// <summary>A playlist's song count and the most pressing thing about them, e.g. "42 songs · 2 to check".</summary>
    private static string Describe(IReadOnlyCollection<TrackRecord> tracks)
    {
        if (tracks.Count == 0) return "No songs yet";
        var pending = tracks.Count(t => Matches(t, TrackFilter.Pending));
        var failed = tracks.Count(t => Matches(t, TrackFilter.Failed));
        var review = tracks.Count(t => Matches(t, TrackFilter.Review));
        var notInLibrary = tracks.Count(t => Matches(t, TrackFilter.NotInLibrary));
        var state = tracks.Any(t => t.Status == TrackStatus.Recording) ? "recording"
            : pending > 0 ? $"{pending} in progress"
            : failed > 0 ? $"{failed} failed"
            : review > 0 ? $"{review} to check"
            : notInLibrary > 0 ? $"{notInLibrary} not in library"
            : "all saved";
        return $"{(tracks.Count == 1 ? "1 song" : $"{tracks.Count} songs")} · {state}";
    }

    private bool InSelectedPlaylist(TrackRecord t) =>
        SelectedPlaylist?.Url is not { } url || string.Equals(t.PlaylistUrl, url, StringComparison.OrdinalIgnoreCase);

    partial void OnSelectedPlaylistChanged(PlaylistItem? value)
    {
        if (value is null)
        {
            SelectedPlaylist = _allSongs; // the list cleared its selection
            return;
        }
        RecountNow();
        TracksView.Refresh();
    }

    private static bool Matches(TrackRecord t, TrackFilter filter) => filter switch
    {
        TrackFilter.NotInLibrary => t.CanMoveToLibrary,
        TrackFilter.Review => t.Status == TrackStatus.Done && t.NeedsReview,
        TrackFilter.Failed => t.Status == TrackStatus.Failed,
        TrackFilter.Pending => t.IsPending,
        _ => true,
    };

    partial void OnFilterChanged(TrackFilter value) => TracksView.Refresh();

    // Settings: every edit is applied immediately.
    partial void OnOutputFolderChanged(string value) =>
        ApplyFolder(value, () => OutputFolder = _service.Settings.OutputFolder, error => OutputFolderError = error, @"Music\Songify");

    partial void OnRecordingFolderChanged(string value) =>
        ApplyFolder(value, () => RecordingFolder = _service.Settings.RecordingFolder, error => RecordingFolderError = error, @"Music\Songify recordings");

    /// <summary>Saves a folder typed in the settings, or puts the previous one back (<paramref name="restore"/>) and says why.</summary>
    private void ApplyFolder(string value, Action restore, Action<string?> setError, string example)
    {
        if (!_loading && (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)))
        {
            restore(); // re-enters with a valid value (and clears the error)
            setError($"Use a full folder path, like C:\\Users\\you\\{example}. Kept the previous folder.");
            return;
        }
        if (Path.IsPathFullyQualified(value)) setError(null);
        PushSettings();
    }

    partial void OnSelectedFormatChanged(AudioFormat value) => PushSettings();
    partial void OnBitrateChanged(int value) => PushSettings();
    partial void OnMonitoringEnabledChanged(bool value) => PushSettings();
    partial void OnPollIntervalMinutesChanged(int value) => PushSettings();
    partial void OnAllowVideoFallbackChanged(bool value) => PushSettings();
    partial void OnLevelOnSaveChanged(bool value) => PushSettings();

    // Saved only when it changes: the "Level volume" window sets it too.
    partial void OnLevelTargetChanged(Choice<double> value)
    {
        if (!_loading) _service.UpdateSettings(s => s.LevelTargetLufs = value.Value);
    }
    partial void OnSpotifyOnlyWhenIdleChanged(bool value) => PushSettings();
    partial void OnSpotifyIdleMinutesChanged(int value) => PushSettings();
    partial void OnCheckForUpdatesChanged(bool value)
    {
        PushSettings();
        if (_loading) return;
        if (value) _ = Update.CheckAsync();
        else Update.Hide();
    }

    partial void OnThemeChanged(AppTheme value)
    {
        if (_loading) return; // App already applied the saved theme
        _themes.Apply(value);
        PushSettings();
    }

    partial void OnFileNameTemplateChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) && !_loading)
        {
            FileNameTemplate = DefaultTemplate; // re-enters with a valid value
            return;
        }
        PushSettings();
    }

    private void PushSettings()
    {
        if (_loading) return;
        _service.UpdateSettings(s =>
        {
            s.OutputFolder = OutputFolder;
            s.RecordingFolder = RecordingFolder;
            s.Format = SelectedFormat;
            s.BitrateKbps = Bitrate;
            s.FileNameTemplate = FileNameTemplate;
            s.MonitoringEnabled = MonitoringEnabled;
            s.PollIntervalMinutes = PollIntervalMinutes;
            s.AllowVideoFallback = AllowVideoFallback;
            s.LevelOnSave = LevelOnSave;
            s.RecordFromSpotify = RecordFromSpotify;
            s.SpotifyRecordingPaused = SpotifyRecordingPaused;
            s.SpotifyOnlyWhenIdle = SpotifyOnlyWhenIdle;
            s.SpotifyIdleMinutes = SpotifyIdleMinutes;
            s.Theme = Theme;
            s.CheckForUpdates = CheckForUpdates;
            s.SetPlaylists(Playlists.Select(p => p.Url).OfType<string>());
        });
    }

    [RelayCommand]
    private void StartAddingPlaylist() => IsAddingPlaylist = true;

    [RelayCommand]
    private void CancelAddingPlaylist()
    {
        IsAddingPlaylist = false;
        NewPlaylistUrl = "";
        PlaylistError = null;
    }

    [RelayCommand]
    private void AddPlaylist()
    {
        var url = NewPlaylistUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !YouTubeUrls.IsYouTubeHost(uri.Host))
        {
            PlaylistError = "Paste a YouTube link, like https://www.youtube.com/playlist?list=…";
            return;
        }
        if (Playlists.Any(p => string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase)))
        {
            PlaylistError = "That playlist is already in the list.";
            return;
        }
        var playlist = new PlaylistItem(url, PlaylistItem.NameFromUrl(url));
        Playlists.Add(playlist);
        CancelAddingPlaylist();
        PushSettings(); // first: a playlist added again shows the songs Songify remembers from it
        SelectedPlaylist = playlist; // shows its songs as they're found
        _service.CheckNow();
    }

    partial void OnNewPlaylistUrlChanged(string value) => PlaylistError = null;

    // "All songs" isn't a playlist.
    private static bool IsPlaylist(PlaylistItem? playlist) => playlist?.Url is not null;

    // Its songs leave the list too, and those waiting to be saved aren't saved; files stay in the save folder. Songify still
    // knows the songs: adding the playlist again brings them back without saving them twice. A song that's also on a
    // playlist that stays moves to it at the next check, which starts now.
    [RelayCommand(CanExecute = nameof(IsPlaylist))]
    private void RemovePlaylist(PlaylistItem? playlist)
    {
        if (!IsPlaylist(playlist)) return;
        if (SelectedPlaylist == playlist) SelectedPlaylist = _allSongs;
        Playlists.Remove(playlist!);
        PushSettings();
        RefreshList();
        if (Playlists.Any(IsPlaylist)) _service.CheckNow();
    }

    [RelayCommand(CanExecute = nameof(IsPlaylist))]
    private void OpenPlaylist(PlaylistItem? playlist)
    {
        if (playlist?.Url is { } url) Shell.Open(url);
    }

    /// <summary>Asks the window to show the Settings window.</summary>
    public event Action? SettingsRequested;

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();

    [RelayCommand]
    private void CheckNow() => _service.CheckNow();

    [RelayCommand]
    private void BrowseFolder()
    {
        if (PickFolder("Choose your music folder: songs go here when you move them to the library", OutputFolder) is { } folder)
            OutputFolder = folder;
    }

    [RelayCommand]
    private void BrowseRecordingFolder()
    {
        if (PickFolder("Choose where new songs are saved until you move them to the library", RecordingFolder) is { } folder)
            RecordingFolder = folder;
    }

    private static string? PickFolder(string title, string current)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            InitialDirectory = Directory.Exists(current) ? current : null,
        };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    [RelayCommand]
    private void OpenOutputFolder() => OpenFolder(OutputFolder);

    [RelayCommand]
    private void OpenRecordingFolder() => OpenFolder(RecordingFolder);

    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Shell.Open(folder);
    }

    /// <summary>Opens the folder of Songify's log (songify.log, selected), for troubleshooting.</summary>
    [RelayCommand]
    private void OpenLogFolder()
    {
        if (AppLog.FilePath is not { } log) return;
        if (File.Exists(log)) Shell.ShowInFolder(log);
        else if (Path.GetDirectoryName(log) is { } folder && Directory.Exists(folder)) Shell.Open(folder);
    }

    // Failed only: saved songs use Redo, which moves the old file out of the way first.
    private bool CanRetrySelected() => SelectedTracks.Any(t => t.Status == TrackStatus.Failed);

    [RelayCommand(CanExecute = nameof(CanRetrySelected))]
    private void RetrySelected()
    {
        foreach (var track in SelectedTracks) _service.Retry(track);
    }

    /// <summary>Asks before songs are redone or removed (set by the window). Anything but true cancels.</summary>
    public Func<Question, bool>? Confirm { get; set; }

    /// <summary>Moves a redone song's file to the Recycle Bin (the window sets it, to own any prompt Windows shows).</summary>
    public Action<string> Recycle { get; set; } = path => RecycleBin.Send(path, IntPtr.Zero);

    /// <summary>Tells the user why some songs weren't redone or removed (set by the window): what happened, then why.</summary>
    public Action<string, string>? ShowProblem { get; set; }

    private static bool CanRedo(TrackRecord track) => track.Status is TrackStatus.Done or TrackStatus.Failed;
    private bool CanRedoSelected() => SelectedTracks.Any(CanRedo);

    [RelayCommand(CanExecute = nameof(CanRedoSelected))]
    private void Redo() => RedoSelected(skipSpotify: false);

    // Without Spotify recording, Redo already takes songs from YouTube Music.
    private bool CanRedoFromYouTubeMusic() => RecordFromSpotify && CanRedoSelected();

    [RelayCommand(CanExecute = nameof(CanRedoFromYouTubeMusic))]
    private void RedoFromYouTubeMusic() => RedoSelected(skipSpotify: true);

    /// <summary>Saves the selected saved or failed songs again; their files go to the Recycle Bin first.</summary>
    private void RedoSelected(bool skipSpotify)
    {
        var tracks = SelectedTracks.Where(CanRedo).ToList();
        if (tracks.Count == 0) return;
        var one = tracks.Count == 1;
        var songs = Songs(tracks.Select(t => t.DisplayTitle).ToList());
        var (theSongs, them) = one ? ("the song", "it") : ("the songs", "them");
        var files = tracks.Any(t => t.FilePath is not null) ? (one ? "Its saved file goes" : "Saved files go") + " to the Recycle Bin, and " : "";
        var question = skipSpotify
            ? new Question($"Redo {songs} from YouTube Music?",
                $"{files}Songify downloads {theSongs} again from YouTube Music"
                + $"{(AllowVideoFallback ? $", or from the video if YouTube Music doesn't have {them}" : "")}. "
                + $"{(one ? "It isn't" : "They aren't")} recorded from Spotify, unless you choose Redo for {them} later.", "Redo")
            : new Question($"Redo {songs}?",
                $"{files}Songify saves {theSongs} again"
                + (RecordFromSpotify ? ", recording from Spotify where it can (in real time, one song at a time)." : "."), "Redo");
        if (Confirm?.Invoke(question) != true) return;

        var notRedone = new List<string>();
        foreach (var track in tracks)
        {
            var title = track.DisplayTitle; // a redo clears it
            try { _service.Redo(track, skipSpotify, Recycle); }
            catch (IOException) { notRedone.Add(title); }
        }
        if (notRedone.Count == 0) return;
        var single = notRedone.Count == 1;
        ShowProblem?.Invoke($"{Songs(notRedone)} {(single ? "wasn't" : "weren't")} redone",
            $"Songify couldn't move {(single ? "its file" : "their files")} to the Recycle Bin:\n\n{NameList(notRedone)}"
            + $"\n\nClose {(single ? "it" : "them")} in any app that has {(single ? "it" : "them")} open, and try again.");
    }

    /// <summary>One song by its title in quotes, or "3 songs".</summary>
    private static string Songs(IReadOnlyList<string> titles) => titles.Count == 1 ? $"\"{titles[0]}\"" : $"{titles.Count} songs";

    /// <summary>Song titles one per line, at most five ("…and 3 more").</summary>
    private static string NameList(IReadOnlyList<string> titles) =>
        string.Join("\n", titles.Take(5)) + (titles.Count > 5 ? $"\n…and {titles.Count - 5} more" : "");

    // Not a song being saved right now: that can't be stopped halfway.
    private static bool CanRemove(TrackRecord track) => !track.IsActive;
    private bool CanRemoveSelected() => SelectedTracks.Any(CanRemove);

    /// <summary>Takes the selected songs off the list for good; their files stay, and they aren't saved again.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveSelected))]
    private void RemoveSongs()
    {
        var tracks = SelectedTracks.Where(CanRemove).ToList();
        if (tracks.Count == 0) return;
        var one = tracks.Count == 1;
        var busy = SelectedTracks.Count - tracks.Count;
        var text = (tracks.Any(t => t.FilePath is not null) ? (one ? "Its saved file stays" : "Saved files stay") + " where " + (one ? "it is" : "they are") + ". " : "")
                   + $"Songify won't save {(one ? "it" : "them")} again, even while {(one ? "it's" : "they're")} on the playlist."
                   + " This can't be undone."
                   + (busy > 0 ? $" {(busy == 1 ? "1 selected song is" : $"{busy} selected songs are")} being saved right now and stay{(busy == 1 ? "s" : "")} on the list." : "");
        var question = new Question($"Remove {Songs(tracks.Select(t => t.DisplayTitle).ToList())} from the list?", text, "Remove",
            Destructive: true);
        if (Confirm?.Invoke(question) != true) return;

        // A worker may have started on one while the question was open.
        var notRemoved = tracks.Where(t => !_service.Remove(t)).Select(t => t.DisplayTitle).ToList();
        RefreshList();
        if (notRemoved.Count == 0) return;
        var single = notRemoved.Count == 1;
        ShowProblem?.Invoke($"{Songs(notRemoved)} {(single ? "wasn't" : "weren't")} removed",
            $"Songify started saving {(single ? "it" : "them")} meanwhile:\n\n{NameList(notRemoved)}"
            + $"\n\nRemove {(single ? "it" : "them")} once {(single ? "it's" : "they're")} done.");
    }

    /// <summary>Asks the window to show the "Level volume" window.</summary>
    public event Action<LevelVolumeViewModel>? LevelVolumeRequested;

    // Not while Songify is closing for an update: the window would be closed mid-run.
    private bool CanLevelVolume() => Update.Stage != UpdateStage.Restarting;

    [RelayCommand(CanExecute = nameof(CanLevelVolume))]
    private void LevelVolume()
    {
        var level = new LevelVolumeViewModel(_service);
        // One target for both: show the one picked there in the settings here.
        level.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LevelVolumeViewModel.Target)) LevelTarget = level.Target;
        };
        LevelVolumeRequested?.Invoke(level);
    }

    /// <summary>Asks the window to show the "Edit song" dialog.</summary>
    public event Action<EditSongViewModel>? EditRequested;

    // Not while Songify is closing for an update: closing would throw away the editor's changes.
    private bool CanEditSong(TrackRecord? track) =>
        track is { Status: TrackStatus.Done, FilePath: not null } && Update.Stage != UpdateStage.Restarting;

    [RelayCommand(CanExecute = nameof(CanEditSong))]
    private void EditSong(TrackRecord? track)
    {
        if (CanEditSong(track)) EditRequested?.Invoke(new EditSongViewModel(_service, track!));
    }

    private bool CanMoveSelectedToLibrary() => SelectedTracks.Any(t => t.CanMoveToLibrary);

    /// <summary>Moves the selected songs that wait in the recording folder to the music folder.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveSelectedToLibrary))]
    private async Task MoveToLibrary()
    {
        var notMoved = new List<string>();
        var reasons = new HashSet<string>();
        var locked = false; // a file another app has open: closing it there helps
        foreach (var track in SelectedTracks.Where(t => t.CanMoveToLibrary).ToList())
        {
            try
            {
                await _service.MoveToLibraryAsync(track);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                notMoved.Add(track.DisplayTitle);
                reasons.Add(ex.Message);
                locked |= ex is IOException;
            }
        }
        if (notMoved.Count == 0) return;
        var single = notMoved.Count == 1;
        var (it, them) = single ? ("it", "it") : ("they", "them");
        ShowProblem?.Invoke($"{Songs(notMoved)} {(single ? "wasn't" : "weren't")} moved to the library",
            $"{NameList(notMoved)}\n\n{string.Join("\n", reasons.Take(3))}\n\n"
            + $"{(single ? "It stays" : "They stay")} where {it} {(single ? "is" : "are")}."
            + (locked ? $" Close {them} in any app that has {them} open, and try again." : ""));
    }

    private bool CanMarkChecked() => SelectedTracks.Any(t => Matches(t, TrackFilter.Review));

    [RelayCommand(CanExecute = nameof(CanMarkChecked))]
    private void MarkChecked()
    {
        foreach (var track in SelectedTracks.Where(t => Matches(t, TrackFilter.Review))) track.MarkChecked();
    }

    [RelayCommand]
    private void ShowInFolder(TrackRecord? track)
    {
        if (track?.FilePath is { } path && File.Exists(path)) Shell.ShowInFolder(path);
    }

    [RelayCommand]
    private void OpenOriginalVideo(TrackRecord? track)
    {
        if (track is not null) Shell.Open(YouTubeUrls.Video(track.VideoId));
    }

    [RelayCommand]
    private void OpenSavedSource(TrackRecord? track)
    {
        if (track?.MatchedVideoId is { } id) Shell.Open(YouTubeUrls.For(track.Source, id));
    }
}
