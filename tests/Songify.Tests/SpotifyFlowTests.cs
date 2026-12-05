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
        public Func<Uri, HttpStatusCode> Status { get; set; } = _ => HttpStatusCode.OK;
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            lock (Hosts) Hosts.Add(uri.Host);
            return Task.FromResult(new HttpResponseMessage(Status(uri)) { Content = new StringContent(Respond(uri)) });
        }
    }

    private sealed class FakeRecorder(Func<Exception?> next) : ISpotifyRecorder
    {
        public int Calls { get; private set; }
        public RecordingOptions? LastOptions { get; private set; }
        public bool IsInstalled { get; init; } = true;
        public void RecoverFromCrash() { }
        public Task<string> RecordAsync(SpotifyTrack track, RecordingOptions options, string workDir,
            Action<RecordingPhase> phase, CancellationToken ct)
        {
            Calls++;
            LastOptions = options;
            phase(RecordingPhase.Recording);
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
        var track = new TrackRecord { VideoId = "abcdefghijk", OriginalTitle = "Daft Punk - Get Lucky", Status = TrackStatus.WaitingToRecord };
        var spotify = new SpotifyTrack("118Opfz7qv2KA1g3Pmyk9T", "Get Lucky", "Daft Punk", null, null, 248, null);
        var plan = new TrackProcessor.SourcePlan(TrackSource.Spotify, spotify.Id,
            new TrackTags("Get Lucky", "Daft Punk", null, "Daft Punk", null), [], 0.9, false, null);
        var job = new SpotifyJob(track, plan, new SpotifyMatch(spotify, 0.9), new ParsedTitle("Daft Punk", "Get Lucky", false));
        return (job, track);
    }

    private static readonly AppSettings Settings = new() { RecordFromSpotify = true, AllowVideoFallback = false };

    [Fact]
    public async Task Spotify_not_playing_the_song_is_retried_later_then_goes_to_youtube()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.DidNotPlay, "Spotify played \"Ad\" by Spotify instead."));
        var processor = Processor(recorder);
        var (job, track) = Job();

        for (var attempt = 1; attempt < TrackProcessor.DidNotPlayAttempts; attempt++)
        {
            var retry = await processor.RecordAsync(job, () => Settings, CancellationToken.None);
            Assert.False(retry.FromYouTube);
            Assert.True(retry.PauseRecordings); // the Free daily limit stops every song
            Assert.InRange(retry.RetryAt!.Value - DateTimeOffset.Now, TimeSpan.FromMinutes(59), TrackProcessor.DidNotPlayRetryDelay);
            Assert.Equal(TrackStatus.WaitingToRecord, track.Status);
            Assert.Contains("Trying again at", track.Note);
        }

        var outcome = await processor.RecordAsync(job, () => Settings, CancellationToken.None);
        Assert.Equal(TrackProcessor.DidNotPlayAttempts, recorder.Calls);
        Assert.Equal(new RecordOutcome(FromYouTube: true, WhyNotSpotify: "Spotify recording failed: Spotify played \"Ad\" by Spotify instead"), outcome);
        Assert.Empty(_web.Hosts); // the download workers take it from YouTube, not the recorder
    }

    [Fact]
    public async Task A_recording_interrupted_by_pc_use_is_retried_without_pausing_other_songs()
    {
        var recorder = new FakeRecorder(() => new SpotifyRecordingException(SpotifyFailure.Interrupted, "The recording kept getting interrupted by keyboard or mouse use."));

        var outcome = await Processor(recorder).RecordAsync(Job().Job, () => Settings, CancellationToken.None);

        Assert.NotNull(outcome.RetryAt);
        Assert.False(outcome.PauseRecordings);
        Assert.False(outcome.FromYouTube);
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

    private static TrackRecord NewTrack() => new()
    {
        VideoId = "abcdefghijk", OriginalTitle = "Daft Punk - Get Lucky", DurationSeconds = 248, Status = TrackStatus.Matching,
    };

    private static string SpotifyHas(Uri uri) => uri.Host switch
    {
        "api.deezer.com" when uri.AbsolutePath == "/search" => """
            {"data":[{"title":"Get Lucky","isrc":"USQX91300809","duration":248,
                      "artist":{"name":"Daft Punk"},"album":{"id":6575789,"title":"Random Access Memories"}}]}
            """,
        "musicbrainz.org" => """{"recordings":[{"relations":[{"url":{"resource":"https://open.spotify.com/track/2Foc5Q5nqNiosCNqttzHof"}}]}]}""",
        "open.spotify.com" => """{"title":"Get Lucky"}""",
        _ => "{}",
    };

    /// <summary>YouTube Music's answer: the album track "Get Lucky" (4:08) with video ID <paramref name="videoId"/>.</summary>
    private static string YouTubeMusicHas(string videoId) => new JsonObject
    {
        ["contents"] = new JsonArray(ParsingTests.Item(videoId, "MUSIC_VIDEO_TYPE_ATV", "Get Lucky",
            ParsingTests.Run("Daft Punk", "MUSIC_PAGE_TYPE_ARTIST"), ParsingTests.Run(" • "),
            ParsingTests.Run("Random Access Memories", "MUSIC_PAGE_TYPE_ALBUM"), ParsingTests.Run(" • "), ParsingTests.Run("4:08"))),
    }.ToJsonString();

    [Fact]
    public async Task A_song_spotify_has_is_queued_to_record_without_asking_youtube_music()
    {
        _web.Respond = SpotifyHas;
        var track = NewTrack();

        var job = await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None);

        Assert.Equal("2Foc5Q5nqNiosCNqttzHof", job!.Match.Track.Id);
        Assert.Equal(TrackStatus.WaitingToRecord, track.Status);
        Assert.DoesNotContain("music.youtube.com", _web.Hosts);
    }

    [Fact]
    public async Task A_song_neither_has_notes_both_reasons_review_reason_first()
    {
        var track = NewTrack();

        Assert.Null(await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None));

        Assert.Equal(["api.deezer.com", "music.youtube.com"], _web.Hosts);
        Assert.Equal(TrackStatus.Failed, track.Status);
        Assert.Equal("No YouTube Music results. Not found on Spotify. Saving the video's audio is turned off.", track.Note);
    }

    [Theory]
    [InlineData("YTMSONG0001")] // a search result
    [InlineData("abcdefghijk")] // the playlist item is itself the album track
    public async Task A_confident_youtube_music_track_needs_no_note_about_spotify(string youTubeMusicId)
    {
        _web.Respond = uri => uri.Host == "music.youtube.com" ? YouTubeMusicHas(youTubeMusicId) : "{}";

        var choice = await Processor(new FakeRecorder(() => null)).ChooseSourceAsync(NewTrack(), Settings, null, CancellationToken.None);

        var plan = Assert.IsType<TrackProcessor.SourcePlan>(choice);
        Assert.Equal((TrackSource.YouTubeMusic, youTubeMusicId, false, (string?)null), (plan.Source, plan.Id, plan.NeedsReview, plan.Note));
        Assert.Contains("api.deezer.com", _web.Hosts); // Spotify was asked first
    }

    [Fact]
    public async Task A_song_handed_back_by_the_recorder_skips_spotify_and_keeps_why()
    {
        _web.Respond = SpotifyHas; // Spotify has it, but recording it failed
        var track = NewTrack();

        await Processor(new FakeRecorder(() => null)).ProcessAsync(track, Settings, CancellationToken.None,
            new RecordOutcome(FromYouTube: true, WhyNotSpotify: "Spotify recording failed: no sound device"));

        Assert.Equal(["music.youtube.com"], _web.Hosts);
        Assert.Equal("No YouTube Music results. Spotify recording failed: no sound device. Saving the video's audio is turned off.", track.Note);
    }

    [Fact]
    public async Task A_song_redone_from_youtube_music_skips_spotify_without_a_note_about_it()
    {
        _web.Respond = SpotifyHas; // Spotify has it, but the user chose YouTube Music
        var track = NewTrack();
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

    [Fact]
    public async Task A_spotify_lookup_outage_fails_the_song_rather_than_settling_for_youtube()
    {
        _web.Status = uri => uri.Host == "api.deezer.com" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Processor(new FakeRecorder(() => null)).ProcessAsync(NewTrack(), Settings, CancellationToken.None));

        Assert.StartsWith("Spotify song lookup failed", ex.Message);
        Assert.DoesNotContain("music.youtube.com", _web.Hosts);
    }

    public void Dispose()
    {
        _http.Dispose();
        _dir.Delete(recursive: true);
    }
}
