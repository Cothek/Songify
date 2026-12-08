using System.Net;
using System.Text.Json.Nodes;
using Songify.Core.Audio;
using Songify.Core.Matching;
using Songify.Core.Models;
using Songify.Core.Processing;
using Songify.Core.Spotify;
using Songify.Core.Tools;
using Songify.Core.YouTube;

namespace Songify.Tests;

/// <summary>
/// TrackProcessor's source choice and Spotify paths with a fake recorder and fake web services (offline; by default
/// nothing finds the song). Video fallback is off so nothing is downloaded.
/// </summary>
public sealed class SpotifyRecordingFlowTests : IDisposable
{
    private readonly FakeWeb _web = new();
    private readonly HttpClient _http;
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("songify-flow-");

    public SpotifyRecordingFlowTests() => _http = new HttpClient(_web);

    /// <summary>Answers every request with <see cref="Respond"/>'s JSON ("{}": no results) and notes the hosts asked.</summary>
    private sealed class FakeWeb : HttpMessageHandler
    {
        public Func<Uri, string> Respond { get; set; } = _ => "{}";
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (Hosts) Hosts.Add(uri.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Respond(uri)) });
        }
    }

    /// <summary>Fails every recording with what <paramref name="next"/> returns, after <see cref="Search"/> if set.</summary>
    private sealed class FakeRecorder(Func<Exception?> next) : ISpotifyRecorder
    {
        public int Calls { get; private set; }
        public RecordingOptions? LastOptions { get; private set; }
        public List<SpotifySongRequest> Songs { get; } = [];
        public bool IsInstalled { get; init; } = true;
        /// <summary>What the Spotify app's search lists; null: no search (the song isn't looked at).</summary>
        public IReadOnlyList<SpotifySearchResult>? Search { get; init; }
        /// <summary>Why the PC isn't idle, reported in turn before anything else (null: held for an update).</summary>
        public IReadOnlyList<string?> Waiting { get; init; } = [];
        public void RecoverFromCrash() { }
        public async Task<SpotifyRecording> RecordAsync(SpotifySongRequest song, RecordingOptions options, string workDir,
            Action<RecordingPhase, string?> phase, CancellationToken ct)
        {
            Calls++;
            LastOptions = options;
            Songs.Add(song);
            foreach (var inUse in Waiting) phase(RecordingPhase.WaitingForIdle, inUse);
            if (Search is not null && song.Found is null)
            {
                phase(RecordingPhase.Searching, null);
                if (await song.Choose(Search, ct) is null) throw new SpotifyRecordingException(SpotifyFailure.NotFound, "Not found on Spotify.");
            }
            phase(RecordingPhase.Recording, null);
            throw next() ?? new InvalidOperationException("no recording in tests");
        }
    }

    private TrackProcessor Processor(ISpotifyRecorder recorder)
    {
        var tools = new ToolManager(Path.Combine(_dir.FullName, "tools"), _http);
        return new TrackProcessor(new YtDlpClient(tools), new YouTubeMusicClient(_http), new SpotifyTrackResolver(_http),
            recorder, new AudioEncoder(tools), new VolumeLeveller(new AudioEncoder(tools), tools, _dir.FullName), _http, _dir.FullName);
    }

    private static (SpotifyJob Job, TrackRecord Track) Job()
    {
        var track = new TrackRecord
        {
            VideoId = "abcdefghijk", OriginalTitle = "Daft Punk - Get Lucky", DurationSeconds = 248, Status = TrackStatus.WaitingToRecord,
        };
        return (new SpotifyJob(track, new ParsedTitle("Daft Punk", "Get Lucky", false)), track);
    }

    private static readonly AppSettings Settings = new() { RecordFromSpotify = true, AllowVideoFallback = false };

    [Fact]
    public async Task Spotify_not_playing_the_song_is_retried_later_then_goes_to_youtube()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.DidNotPlay, "Spotify played \"Ad\" by Spotify instead."));
        var processor = Processor(recorder);
        var (job, track) = Job();

        for (var attempt = 1; attempt < TrackProcessor.RecordAttempts; attempt++)
        {
            var retry = await processor.RecordAsync(job, () => Settings, CancellationToken.None);
            Assert.False(retry.FromYouTube);
            Assert.Equal("Spotify didn't play the last song", retry.PausedBecause); // the Free daily limit stops every song
            Assert.InRange(retry.RetryAt!.Value - DateTimeOffset.Now, TimeSpan.FromMinutes(59), TrackProcessor.DidNotPlayRetryDelay);
            Assert.Equal(TrackStatus.WaitingToRecord, track.Status);
            Assert.Contains("Trying again at", track.Note);
        }

        var outcome = await processor.RecordAsync(job, () => Settings, CancellationToken.None);
        Assert.Equal(TrackProcessor.RecordAttempts, recorder.Calls);
        Assert.Equal(new RecordOutcome(FromYouTube: true, WhyNotSpotify: "Spotify recording failed: Spotify played \"Ad\" by Spotify instead"), outcome);
        Assert.Empty(_web.Hosts); // the download workers take it from YouTube, not the recorder
    }

    [Fact]
    public async Task A_recording_interrupted_by_pc_use_is_retried_without_pausing_other_songs()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.Interrupted, "The recording kept getting interrupted."));

        var outcome = await Processor(recorder).RecordAsync(Job().Job, () => Settings, CancellationToken.None);

        Assert.NotNull(outcome.RetryAt);
        Assert.Null(outcome.PausedBecause);
        Assert.False(outcome.FromYouTube);
    }

    [Fact]
    public async Task A_spotify_that_does_not_respond_pauses_recordings_and_is_retried_before_youtube()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.NotResponding, "Spotify isn't responding."));
        var processor = Processor(recorder);
        var (job, track) = Job();

        for (var attempt = 1; attempt < TrackProcessor.RecordAttempts; attempt++)
        {
            var retry = await processor.RecordAsync(job, () => Settings, CancellationToken.None);
            Assert.False(retry.FromYouTube);
            Assert.Equal(TrackProcessor.NotRespondingPause, retry.PausedBecause); // other songs would hit the same Spotify
            Assert.InRange(retry.RetryAt!.Value - DateTimeOffset.Now, TimeSpan.FromMinutes(14), TrackProcessor.NotRespondingRetryDelay);
            Assert.Equal("Spotify isn't responding. Trying again at " + $"{retry.RetryAt:t}.", track.Note);
        }

        var outcome = await processor.RecordAsync(job, () => Settings, CancellationToken.None);
        Assert.Equal(new RecordOutcome(FromYouTube: true, WhyNotSpotify: "Spotify recording failed: Spotify isn't responding"), outcome);
    }

    [Fact]
    public async Task A_spotify_playing_on_another_device_pauses_recordings_with_its_own_note()
    {
        var processor = Processor(new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.PlaysElsewhere, "Spotify plays on BOHEMOTH, not on this PC.")));
        Task<RecordOutcome> Next() => processor.RecordAsync(Job().Job, () => Settings, CancellationToken.None);

        var retry = await Next();
        Assert.Equal(TrackProcessor.PlaysElsewherePause, retry.PausedBecause);
        Assert.InRange(retry.RetryAt!.Value - DateTimeOffset.Now, TimeSpan.FromMinutes(14), TrackProcessor.NotRespondingRetryDelay);
        Assert.NotNull((await Next()).RetryAt);
        Assert.True((await Next()).FromYouTube); // counts toward the same in-a-row limit as a hung Spotify
    }

    [Fact]
    public async Task A_spotify_that_stays_stuck_sends_the_next_songs_to_youtube_until_it_responds_again()
    {
        var failure = SpotifyFailure.NotResponding;
        var processor = Processor(new FakeRecorder(() => new SpotifyRecordingException(failure, "Spotify isn't responding.")));
        Task<RecordOutcome> Next() => processor.RecordAsync(Job().Job, () => Settings, CancellationToken.None);

        Assert.NotNull((await Next()).RetryAt);
        Assert.NotNull((await Next()).RetryAt);
        Assert.True((await Next()).FromYouTube); // the third song in a row: no more pauses
        Assert.True((await Next()).FromYouTube);

        failure = SpotifyFailure.NotFound; // Spotify searched: it responds again
        await Next();
        failure = SpotifyFailure.NotResponding;
        Assert.NotNull((await Next()).RetryAt);
    }

    [Fact]
    public async Task Any_recorder_error_sends_the_song_to_youtube()
    {
        var processor = Processor(new FakeRecorder(() => new System.Runtime.InteropServices.COMException("no sound device")));

        var outcome = await processor.RecordAsync(Job().Job, () => Settings, CancellationToken.None);

        Assert.True(outcome.FromYouTube);
        Assert.Equal("Spotify recording failed: unexpected error (no sound device)", outcome.WhyNotSpotify);
    }

    [Fact]
    public async Task Turning_spotify_recording_off_skips_the_recorder()
    {
        var recorder = new FakeRecorder(() => null);

        var outcome = await Processor(recorder).RecordAsync(Job().Job, () => new AppSettings { RecordFromSpotify = false }, CancellationToken.None);

        Assert.Equal(0, recorder.Calls);
        Assert.Equal(RecordOutcome.TurnedOff, outcome);
    }

    [Fact]
    public async Task Turning_spotify_recording_off_while_waiting_to_record_leaves_no_failure_note()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.TurnedOff, "Recording from Spotify was turned off."));

        var outcome = await Processor(recorder).RecordAsync(Job().Job, () => Settings, CancellationToken.None);

        Assert.Equal(RecordOutcome.TurnedOff, outcome);
        Assert.Null(outcome.WhyNotSpotify);
    }

    [Fact]
    public async Task The_recorder_is_told_when_an_update_holds_new_recordings()
    {
        var recorder = new FakeRecorder(() => null);
        var held = true;

        await Processor(recorder).RecordAsync(Job().Job, () => Settings, CancellationToken.None, () => held);

        Assert.True(recorder.LastOptions!.Held());
        held = false;
        Assert.False(recorder.LastOptions.Held()); // read live while the recorder waits
    }

    [Fact]
    public async Task A_song_taken_off_the_list_is_not_recorded()
    {
        var recorder = new FakeRecorder(() => null);
        var wanted = true;

        await Processor(recorder).RecordAsync(Job().Job, () => Settings, CancellationToken.None, wanted: () => wanted);
        Assert.True(recorder.LastOptions!.StillWanted());
        wanted = false;
        Assert.False(recorder.LastOptions.StillWanted()); // read live while the recorder waits for the PC to be idle

        var outcome = await Processor(recorder).RecordAsync(Job().Job, () => Settings, CancellationToken.None, wanted: () => false);
        Assert.Equal(1, recorder.Calls); // the second never reached the recorder
        Assert.Equal(RecordOutcome.TurnedOff, outcome);
    }

    private static TrackRecord NewTrack() => new()
    {
        VideoId = "abcdefghijk", OriginalTitle = "Daft Punk - Get Lucky", DurationSeconds = 248, Status = TrackStatus.Matching,
    };

    /// <summary>YouTube Music's answer: the album track "Get Lucky" (4:08) with video ID <paramref name="videoId"/>.</summary>
    private static string YouTubeMusicHas(string videoId) => new JsonObject
    {
        ["contents"] = new JsonArray(ParsingTests.Item(videoId, "MUSIC_VIDEO_TYPE_ATV", "Get Lucky",
            ParsingTests.Run("Daft Punk", "MUSIC_PAGE_TYPE_ARTIST"), ParsingTests.Run(" • "),
            ParsingTests.Run("Random Access Memories", "MUSIC_PAGE_TYPE_ALBUM"), ParsingTests.Run(" • "), ParsingTests.Run("4:08"))),
    }.ToJsonString();

    [Fact]
    public async Task With_spotify_recording_on_every_song_goes_to_the_recorder_which_looks_it_up()
    {
        var track = NewTrack();

        var job = await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None);

        Assert.Same(track, job!.Track);
        Assert.Null(job.Found);
        Assert.Equal(TrackStatus.WaitingToRecord, track.Status);
        Assert.Equal(TrackProcessor.InLineNote, track.Note);
        Assert.Empty(_web.Hosts); // the Spotify app is searched later, by the recorder
    }

    [Fact]
    public async Task A_song_waiting_to_record_says_what_it_waits_for()
    {
        var (job, track) = Job();
        var notes = new List<string?>();
        track.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TrackRecord.Note)) notes.Add(track.Note); };
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.TurnedOff, "Recording from Spotify was turned off."))
        {
            Waiting = ["this PC was used 2 min ago", "Google Chrome is playing sound", null],
        };

        await Processor(recorder).RecordAsync(job, () => Settings, CancellationToken.None);

        Assert.Equal(
        [
            "Looked up and recorded in Spotify once this PC has been idle for 5 min. Waiting because this PC was used 2 min ago.",
            "Looked up and recorded in Spotify once this PC has been idle for 5 min. Waiting because Google Chrome is playing sound.",
            TrackProcessor.UpdateNote, // held for an update
            null, // recording
        ], notes);
    }

    [Fact]
    public async Task Pausing_recording_reaches_the_recorder_and_the_waiting_song_says_so()
    {
        var (job, track) = Job();
        var settings = Settings.Clone();
        settings.SpotifyRecordingPaused = true;
        var notes = new List<string?>();
        track.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TrackRecord.Note)) notes.Add(track.Note); };
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.TurnedOff, "Recording from Spotify was turned off."))
        {
            Waiting = [null],
        };

        await Processor(recorder).RecordAsync(job, () => settings, CancellationToken.None);

        Assert.Equal(TrackProcessor.PausedNote, notes[0]);
        Assert.True(recorder.LastOptions!.Paused());
        Assert.False(recorder.LastOptions.Held()); // not an update: that one doesn't stop a recording under way
        settings.SpotifyRecordingPaused = false; // read live: resuming reaches a recording already waiting
        Assert.False(recorder.LastOptions.Paused());
    }

    [Fact]
    public async Task A_song_spotify_does_not_have_goes_to_youtube()
    {
        var recorder = new FakeRecorder(() => null) { Search = [new("2dTdMZKVM5u3Hx9zDkoEJi", "Get Bloody (Get Lucky Parody)", ["Tobuscus"])] };
        var (job, _) = Job();

        var outcome = await Processor(recorder).RecordAsync(job, () => Settings, CancellationToken.None);

        Assert.Equal("Daft Punk Get Lucky", recorder.Songs.Single().Query);
        Assert.Equal(new RecordOutcome(FromYouTube: true, WhyNotSpotify: TrackProcessor.NotOnSpotify), outcome);
        Assert.Null(job.Found);
    }

    [Fact]
    public async Task A_song_found_on_spotify_is_not_searched_for_again_when_recording_is_retried()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.DidNotPlay, "Spotify played \"Ad\" by Spotify instead."))
        {
            Search = [new("2Foc5Q5nqNiosCNqttzHof", "Get Lucky (Radio Edit)", ["Daft Punk", "Pharrell Williams", "Nile Rodgers"])],
        };
        _web.Respond = uri => uri.AbsolutePath == "/embed/track/2Foc5Q5nqNiosCNqttzHof"
            ? SpotifyResolverTests.EmbedPage("2Foc5Q5nqNiosCNqttzHof", "Get Lucky (Radio Edit)", ["Daft Punk", "Pharrell Williams", "Nile Rodgers"], 247)
            : "{}";
        var processor = Processor(recorder);
        var (job, track) = Job();

        await processor.RecordAsync(job, () => Settings, CancellationToken.None);
        Assert.Equal(TrackStatus.WaitingToRecord, track.Status); // tried again later
        await processor.RecordAsync(job, () => Settings, CancellationToken.None);

        Assert.Equal("2Foc5Q5nqNiosCNqttzHof", job.Found!.Track.Id);
        Assert.Null(recorder.Songs[0].Found);
        Assert.Same(job.Found, recorder.Songs[1].Found);
    }

    [Fact]
    public async Task A_song_chosen_without_its_track_page_is_searched_for_again_next_time()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.DidNotPlay, "Spotify played \"Ad\" by Spotify instead."))
        {
            Search = [new("2Foc5Q5nqNiosCNqttzHof", "Get Lucky (Radio Edit)", ["Daft Punk"])],
        };
        var processor = Processor(recorder);
        var (job, _) = Job(); // the fake web has no track pages: the length stays unknown

        await processor.RecordAsync(job, () => Settings, CancellationToken.None);
        await processor.RecordAsync(job, () => Settings, CancellationToken.None);

        Assert.Null(job.Found);
        Assert.All(recorder.Songs, s => Assert.Null(s.Found));
    }

    [Fact]
    public async Task A_song_neither_has_notes_both_reasons_review_reason_first()
    {
        var track = NewTrack();

        Assert.Null(await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None,
            new RecordOutcome(FromYouTube: true, WhyNotSpotify: TrackProcessor.NotOnSpotify)));

        Assert.Equal(["music.youtube.com"], _web.Hosts);
        Assert.Equal(TrackStatus.Failed, track.Status);
        Assert.Equal("No YouTube Music results. Not found on Spotify. Saving the video's audio is turned off.", track.Note);
    }

    [Theory]
    [InlineData("YTMSONG0001")] // a search result
    [InlineData("abcdefghijk")] // the playlist item is itself the album track
    public async Task A_confident_youtube_music_track_needs_no_note_about_spotify(string youTubeMusicId)
    {
        _web.Respond = uri => uri.Host == "music.youtube.com" ? YouTubeMusicHas(youTubeMusicId) : "{}";

        var choice = await Processor(new FakeRecorder(() => null)).ChooseSourceAsync(NewTrack(), Settings,
            new RecordOutcome(FromYouTube: true, WhyNotSpotify: TrackProcessor.NotOnSpotify), CancellationToken.None);

        var plan = Assert.IsType<TrackProcessor.SourcePlan>(choice);
        Assert.Equal((TrackSource.YouTubeMusic, youTubeMusicId, false, (string?)null), (plan.Source, plan.Id, plan.NeedsReview, plan.Note));
    }

    [Fact]
    public async Task A_song_handed_back_by_the_recorder_skips_spotify_and_keeps_why()
    {
        var track = NewTrack(); // Spotify has it, but recording it failed

        await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None,
            new RecordOutcome(FromYouTube: true, WhyNotSpotify: "Spotify recording failed: no sound device"));

        Assert.Equal(["music.youtube.com"], _web.Hosts);
        Assert.Equal("No YouTube Music results. Spotify recording failed: no sound device. Saving the video's audio is turned off.", track.Note);
    }

    [Fact]
    public async Task A_song_redone_from_youtube_music_skips_spotify_without_a_note_about_it()
    {
        var track = NewTrack(); // Spotify may have it, but the user chose YouTube Music
        track.SkipSpotify = true;

        Assert.Null(await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None));

        Assert.Equal(["music.youtube.com"], _web.Hosts);
        Assert.Equal("No YouTube Music results. Saving the video's audio is turned off.", track.Note);
    }

    [Fact]
    public async Task Without_the_spotify_app_songs_come_from_youtube_music_without_a_lookup()
    {
        var track = NewTrack();
        var processor = Processor(new FakeRecorder(() => null) { IsInstalled = false });

        await processor.ProcessAsync(track, Settings, CancellationToken.None);

        Assert.True(processor.SpotifyMissing); // the settings say so, rather than every song's note
        Assert.Equal(["music.youtube.com"], _web.Hosts);
        Assert.Equal("No YouTube Music results. Saving the video's audio is turned off.", track.Note);
    }

    [Fact]
    public async Task With_spotify_recording_off_songs_come_from_youtube_music()
    {
        var track = NewTrack();

        await Processor(new FakeRecorder(() => null))
            .ProcessAsync(track, new AppSettings { RecordFromSpotify = false, AllowVideoFallback = false }, CancellationToken.None);

        Assert.Equal(["music.youtube.com"], _web.Hosts);
        Assert.Equal("No YouTube Music results. Saving the video's audio is turned off.", track.Note);
    }

    public void Dispose()
    {
        _http.Dispose();
        _dir.Delete(recursive: true);
    }
}

public class WaitingNoteTests
{
    [Fact]
    public Task A_restart_clears_what_unfinished_songs_were_waiting_for() => TempService.RunAsync("notes",
        paths => Songify.Core.Infrastructure.JsonFile.Save(paths.LibraryFile, new List<TrackRecord>
        {
            new() { VideoId = "inlineinlin", OriginalTitle = "a", Status = TrackStatus.WaitingToRecord, Note = TrackProcessor.InLineNote },
            // Closing Songify while the recorder waited for the PC to be idle leaves the song queued with its note.
            new() { VideoId = "idleidleidl", OriginalTitle = "b", Status = TrackStatus.Queued, Note = "… Waiting because this PC was used 2 min ago." },
            new() { VideoId = "failedfaile", OriginalTitle = "c", Status = TrackStatus.Failed, Note = "No YouTube Music results." },
        }),
        service =>
        {
            var tracks = service.GetTracks().ToDictionary(t => t.VideoId);
            Assert.Null(tracks["inlineinlin"].Note);
            Assert.Equal(TrackStatus.Queued, tracks["inlineinlin"].Status);
            Assert.Null(tracks["idleidleidl"].Note);
            Assert.Equal("No YouTube Music results.", tracks["failedfaile"].Note); // a result, not a wait
            return Task.CompletedTask;
        });
}
