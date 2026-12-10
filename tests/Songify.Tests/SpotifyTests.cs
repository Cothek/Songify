using System.Text.Json.Nodes;
using Songify.Core.Audio;
using Songify.Core.Matching;
using Songify.Core.Models;
using Songify.Core.Processing;
using Songify.Core.Spotify;
using Songify.Core.Tools;
using Songify.Core.YouTube;

namespace Songify.Tests;

public class RecordingCutterTests
{
    private const float Loud = -15f;
    private const float Silent = float.NegativeInfinity;

    /// <summary>Envelope from (seconds, loud?) segments, 100 blocks per second.</summary>
    private static List<float> Envelope(params (double Seconds, bool Loud)[] parts) =>
        parts.SelectMany(p => Enumerable.Repeat(p.Loud ? Loud : Silent, (int)Math.Round(p.Seconds * 100))).ToList();

    [Fact]
    public void Silent_from_checks_only_the_blocks_from_the_song_on()
    {
        Assert.True(RecordingCutter.SilentFrom(Envelope((10, false)), 0)); // nothing reached this PC
        Assert.True(RecordingCutter.SilentFrom(Envelope((2, true), (10, false)), 200)); // only the sound before counts as not the song's
        Assert.False(RecordingCutter.SilentFrom(Envelope((10, false), (0.01, true)), 0)); // one loud block is sound
        Assert.False(RecordingCutter.SilentFrom(Envelope((0.01, true)), -5)); // a start before the capture counts from its start
        Assert.True(RecordingCutter.SilentFrom(Envelope((1, true)), 500)); // no blocks since: the recorder checks for that first
    }

    [Fact]
    public void Song_after_leading_silence_is_cut_at_its_first_sound_and_last_sound()
    {
        // 5 s of nothing while Spotify starts, the 30 s song, then 1 s of silence before the next change.
        var env = Envelope((5, false), (30, true), (1, false));
        var song = RecordingCutter.FindSong(env, songChange: 480, nextChange: env.Count);
        Assert.Equal((500, 3500), song);
    }

    [Fact]
    public void An_ads_tail_before_the_change_is_skipped()
    {
        // Ad audio runs until 0.3 s before Spotify reports the song; 0.5 s gap; song.
        var env = Envelope((10, true), (0.5, false), (20, true));
        var song = RecordingCutter.FindSong(env, songChange: 1030, nextChange: env.Count);
        Assert.Equal((1050, 3050), song);
    }

    [Fact]
    public void A_quiet_moment_inside_the_song_does_not_move_the_start()
    {
        // The song starts with a short note, pauses 0.3 s, then continues.
        var env = Envelope((5, false), (0.5, true), (0.3, false), (20, true));
        var song = RecordingCutter.FindSong(env, songChange: 480, nextChange: env.Count);
        Assert.Equal(500, song!.Value.Start);
    }

    [Fact]
    public void Without_any_gap_the_song_starts_at_the_change()
    {
        var env = Envelope((30, true));
        var song = RecordingCutter.FindSong(env, songChange: 1000, nextChange: 2500);
        Assert.Equal((1000, 2500), song);
    }

    [Fact]
    public void Sound_after_the_next_change_is_not_part_of_the_song()
    {
        var env = Envelope((1, false), (10, true), (0.4, false), (5, true));
        var song = RecordingCutter.FindSong(env, songChange: 90, nextChange: 1130);
        Assert.Equal((100, 1100), song);
    }

    [Fact]
    public void A_late_change_still_finds_the_real_start_not_a_pause_inside_the_song()
    {
        // The song starts at 5 s, Spotify reports it 1 s later, and the song pauses 0.3 s at 7 s.
        var env = Envelope((5, false), (2, true), (0.3, false), (20, true));
        var song = RecordingCutter.FindSong(env, songChange: 600, nextChange: env.Count);
        Assert.Equal(500, song!.Value.Start);
    }

    [Fact]
    public void An_ad_running_straight_into_the_song_cuts_at_the_change_not_at_a_later_pause()
    {
        // Ad until 10 s with no gap, song from 10 s with a 0.3 s pause 1.5 s in.
        var env = Envelope((10, true), (1.5, true), (0.3, false), (20, true));
        var song = RecordingCutter.FindSong(env, songChange: 1000, nextChange: env.Count);
        Assert.Equal(1000, song!.Value.Start);
    }

    [Fact]
    public void A_songs_own_silent_ending_is_kept_when_its_length_is_known()
    {
        // The 12 s song's last 5 s are silence (seen: "At Last, Sunrise", 2:02 with 5.6 s of silence at the end),
        // then Spotify reports the next track 0.5 s later.
        var env = Envelope((1, false), (7, true), (5.5, false), (3, true));
        var song = RecordingCutter.FindSong(env, songChange: 90, nextChange: 1350, songBlocks: 1200);
        Assert.Equal((100, 1300), song);
    }

    [Fact]
    public void The_next_tracks_length_at_a_track_change_is_ignored()
    {
        var length = ReportedLength.Update(0, 189, 0);              // the song's first read, at its start
        length = ReportedLength.Update(length, 189, 92);            // inside the song
        Assert.Equal(189, ReportedLength.Update(length, 283, 0));   // still the song's title, the next track's length
        Assert.Equal(190, ReportedLength.Update(length, 190, 4.5)); // a corrected length from inside the song counts
        Assert.Equal(189, ReportedLength.Update(length, 0, 100));   // no length: keep the known one
    }

    [Fact]
    public void A_known_length_never_reaches_past_the_next_change()
    {
        var env = Envelope((1, false), (7, true), (2, false), (3, true));
        var song = RecordingCutter.FindSong(env, songChange: 90, nextChange: 1000, songBlocks: 1200);
        Assert.Equal((100, 1000), song);
    }

    [Fact]
    public void A_silent_capture_has_no_song()
    {
        var env = Envelope((10, false));
        Assert.Null(RecordingCutter.FindSong(env, songChange: 100, nextChange: env.Count));
    }

    [Fact]
    public void Loudness_of_full_scale_and_silence()
    {
        Assert.Equal(0, RecordingCutter.Db(4, 4), 3);
        Assert.Equal(float.NegativeInfinity, RecordingCutter.Db(0, 100));
        Assert.True(RecordingCutter.IsSilent(RecordingCutter.Db(1e-8 * 100, 100))); // -80 dB
    }
}

public class SpotifyResolverTests
{
    private static readonly SpotifyTrack GetLucky =
        new("118Opfz7qv2KA1g3Pmyk9T", "Get Lucky (Radio Edit - feat. Pharrell Williams and Nile Rodgers)", ["Daft Punk"],
            2013, 248, null);

    private const string AlbumVersion = "69kOkLUCkxIZYexIgSG8rq", RadioEdit = "2Foc5Q5nqNiosCNqttzHof", Karaoke = "1oS6VUidQDkkpN3FFHqIN2";

    /// <summary>A Spotify embed page for a track, shaped like the real one (trimmed).</summary>
    internal static string EmbedPage(string id, string title, string[] artists, int seconds, bool playable = true)
    {
        var entity = new JsonObject
        {
            ["type"] = "track", ["name"] = title, ["title"] = title, ["uri"] = $"spotify:track:{id}", ["id"] = id,
            ["artists"] = new JsonArray(artists.Select(a => (JsonNode)new JsonObject { ["name"] = a, ["uri"] = "spotify:artist:x" }).ToArray()),
            ["duration"] = seconds * 1000 + 371, ["isPlayable"] = playable,
            ["releaseDate"] = new JsonObject { ["isoString"] = "2013-04-19T00:00:00Z" },
            ["visualIdentity"] = new JsonObject
            {
                ["image"] = new JsonArray(
                    new JsonObject { ["url"] = "https://i/300", ["maxWidth"] = 300 },
                    new JsonObject { ["url"] = "https://i/640", ["maxWidth"] = 640 },
                    new JsonObject { ["url"] = "https://i/64", ["maxWidth"] = 64 }),
            },
        };
        var data = new JsonObject
        {
            ["props"] = new JsonObject { ["pageProps"] = new JsonObject { ["state"] = new JsonObject { ["data"] = new JsonObject { ["entity"] = entity } } } },
            ["page"] = "/track/[id]",
        };
        return $"""<html><body><div id="__next"></div><script id="__NEXT_DATA__" type="application/json">{data.ToJsonString()}</script></body></html>""";
    }

    [Fact]
    public void Reads_a_track_from_its_embed_page()
    {
        var (track, playable) = SpotifyTrackResolver.ParseEmbed(
            EmbedPage(RadioEdit, "Get Lucky (Radio Edit) [feat. Pharrell Williams and Nile Rodgers]", ["Daft Punk", "Pharrell Williams", "Nile Rodgers"], 247))!.Value;

        Assert.True(playable);
        Assert.Equal((RadioEdit, "Get Lucky (Radio Edit) [feat. Pharrell Williams and Nile Rodgers]", 2013, 247, "https://i/640"),
            (track.Id, track.Title, track.Year, track.DurationSeconds, track.CoverUrl));
        Assert.Equal("Daft Punk, Pharrell Williams, Nile Rodgers", track.Artist);
        Assert.Equal("Daft Punk", track.LeadArtist);
        Assert.Null(SpotifyTrackResolver.ParseEmbed("<html>no data</html>"));
        Assert.Null(SpotifyTrackResolver.ParseEmbed("""<script id="__NEXT_DATA__" type="application/json">{"props":{}}</script>"""));
    }

    private static SpotifySearchResult Result(string id, string title, params string[] artists) => new(id, title, artists);

    /// <summary>What the Spotify app lists for "Daft Punk Get Lucky": the album version first.</summary>
    private static readonly SpotifySearchResult[] GetLuckyResults =
    [
        Result(AlbumVersion, "Get Lucky (feat. Pharrell Williams and Nile Rodgers)", "Daft Punk", "Pharrell Williams", "Nile Rodgers"),
        Result(Karaoke, "Get Lucky (Karaoke Version) - Originally Performed By Daft Punk", "Philadelphia Brothers"),
        Result(RadioEdit, "Get Lucky (Radio Edit) [feat. Pharrell Williams and Nile Rodgers]", "Daft Punk", "Pharrell Williams", "Nile Rodgers"),
    ];

    private static string GetLuckyPages(int call, Uri uri) => uri.AbsolutePath switch
    {
        "/embed/track/" + AlbumVersion => EmbedPage(AlbumVersion, "Get Lucky (feat. Pharrell Williams and Nile Rodgers)", ["Daft Punk", "Pharrell Williams", "Nile Rodgers"], 369),
        "/embed/track/" + RadioEdit => EmbedPage(RadioEdit, "Get Lucky (Radio Edit) [feat. Pharrell Williams and Nile Rodgers]", ["Daft Punk", "Pharrell Williams", "Nile Rodgers"], 247),
        _ => throw new HttpRequestException($"unexpected {uri}"),
    };

    private static readonly ParsedTitle Video = new("Daft Punk", "Get Lucky", false);

    [Fact]
    public async Task The_version_as_long_as_the_video_wins_over_spotifys_top_result()
    {
        var asked = new List<string>();
        var resolver = new SpotifyTrackResolver(new HttpClient(new FakeHttp((call, uri) => { asked.Add(uri.AbsolutePath); return Page(GetLuckyPages(call, uri)); })));

        var match = await resolver.ChooseAsync(Video, 248, 0.7, GetLuckyResults, default);

        Assert.Equal(RadioEdit, match!.Track.Id);
        Assert.Equal(247, match.Track.DurationSeconds);
        Assert.DoesNotContain("/embed/track/" + Karaoke, asked); // another artist's version isn't worth a look
    }

    [Fact]
    public async Task Without_track_pages_the_song_is_still_chosen_by_title_and_artist()
    {
        var resolver = new SpotifyTrackResolver(new HttpClient(new FakeHttp((_, _) => throw new HttpRequestException("No such host is known."))));

        var match = await resolver.ChooseAsync(Video, 248, 0.7, GetLuckyResults, default);

        Assert.Equal(AlbumVersion, match!.Track.Id); // Spotify's ranking decides
        Assert.Equal(["Daft Punk", "Pharrell Williams", "Nile Rodgers"], match.Track.Artists);
        Assert.Null(match.Track.DurationSeconds);
    }

    [Fact]
    public async Task A_song_spotify_lists_only_by_others_or_cannot_play_is_not_found()
    {
        var notPlayable = new SpotifyTrackResolver(new HttpClient(new FakeHttp((_, uri) =>
            Page(EmbedPage(uri.Segments[^1], "Get Lucky", ["Daft Punk"], 248, playable: false)))));
        Assert.Null(await notPlayable.ChooseAsync(Video, 248, 0.7, [Result(RadioEdit, "Get Lucky", "Daft Punk")], default));

        var resolver = new SpotifyTrackResolver(new HttpClient(new FakeHttp((_, uri) => throw new HttpRequestException($"unexpected {uri}"))));
        Assert.Null(await resolver.ChooseAsync(Video, 248, 0.7, [GetLuckyResults[1]], default));
        Assert.Null(await resolver.ChooseAsync(Video, 248, 0.7, [], default));
    }

    private static HttpResponseMessage Page(string html) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(html) };

    [Fact]
    public void An_embed_page_shaped_differently_has_no_track()
    {
        Assert.Null(SpotifyTrackResolver.ParseEmbed("""<script id="__NEXT_DATA__" type="application/json">{"props":{"pageProps":{"state":{"data":{"entity":{"uri":"spotify:track:x","name":"x","artists":{"name":"a"}}}}}}}</script>"""));
        Assert.Null(SpotifyTrackResolver.ParseEmbed("""<script id="__NEXT_DATA__" type="application/json">{"props":[1,2]}</script>"""));
    }

    [Fact]
    public void A_recording_is_tagged_from_the_track_page_and_what_spotify_played()
    {
        var track = new SpotifyTrack(RadioEdit, "Get Lucky (Radio Edit)", ["Daft Punk", "Pharrell Williams"], 2013, 248, "https://i/640");

        var plan = TrackProcessor.SpotifyPlan(new SpotifyRecording("x.wav", new SpotifyMatch(track, 0.95), "Get Lucky", "Daft Punk"));

        Assert.Equal(new TrackTags("Get Lucky (Radio Edit)", "Daft Punk, Pharrell Williams", "Get Lucky", "Daft Punk",
            "https://open.spotify.com/track/" + RadioEdit, 2013), plan.Tags);
        Assert.Equal((TrackSource.Spotify, RadioEdit, false, (string?)null), (plan.Source, plan.Id, plan.NeedsReview, plan.Note));
        Assert.Equal(["https://i/640"], plan.CoverUrls);

        var compilation = TrackProcessor.SpotifyPlan(new SpotifyRecording("x.wav", new SpotifyMatch(track, 0.95), "Now 85", "Various Artists"));
        Assert.Equal("Various Artists", compilation.Tags.AlbumArtist);
        var unknown = TrackProcessor.SpotifyPlan(new SpotifyRecording("x.wav", new SpotifyMatch(track, 0.75), null, null));
        Assert.Equal(("Daft Punk", true), (unknown.Tags.AlbumArtist, unknown.NeedsReview));
    }

    [Theory]
    [InlineData("Get Lucky (feat. Pharrell Williams & Nile Rodgers) - Radio Edit", "Daft Punk, Pharrell Williams, Nile Rodgers", true)]
    [InlineData("Get Lucky", "Daft Punk", true)]
    [InlineData("Get Lucky", null, true)]
    [InlineData("Advertisement", "Spotify", false)]
    [InlineData("Get Lucky", "Some Cover Band", false)]
    [InlineData("Instant Crush", "Daft Punk", false)]
    [InlineData(null, "Daft Punk", false)]
    public void Recognizes_the_song_spotify_reports_as_playing(string? title, string? artist, bool expected) =>
        Assert.Equal(expected, SpotifyTrackResolver.IsSameSong(GetLucky, title, artist));
}

public class SpotifyOutputTests
{
    [Fact]
    public void Original_saves_recordings_as_vorbis_at_spotify_free_quality()
    {
        var plan = AudioEncoder.PlanRecordingOutput(AudioFormat.Original, 320);
        Assert.Equal(".ogg", plan.Extension);
        Assert.Equal(["-c:a", "libvorbis", "-b:a", "160k"], plan.AudioArgs);
        Assert.Equal(CoverEmbedding.VorbisComment, plan.Cover);
        Assert.Equal("Vorbis 160 kbps (Spotify's quality)", plan.Quality);
    }

    [Fact]
    public void Other_formats_encode_recordings_as_chosen()
    {
        var mp3 = AudioEncoder.PlanRecordingOutput(AudioFormat.Mp3, 256);
        Assert.Equal(".mp3", mp3.Extension);
        Assert.Equal(AudioEncoder.PlanOutput(AudioFormat.Mp3, 256, null, null).AudioArgs, mp3.AudioArgs);
        Assert.Equal("MP3 256 kbps", mp3.Quality);
        Assert.Equal(".flac", AudioEncoder.PlanRecordingOutput(AudioFormat.Flac, 256).Extension);
    }

    [Fact]
    public void Spotify_recording_is_on_by_default_and_idle_minutes_are_sanitized()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.RecordFromSpotify);
        Assert.True(defaults.SpotifyOnlyWhenIdle);
        Assert.Equal(defaults.SpotifyIdleMinutes, new AppSettings { SpotifyIdleMinutes = 0 }.Sanitize().SpotifyIdleMinutes);
    }

    [Theory]
    [InlineData(TrackStatus.WaitingToRecord)]
    [InlineData(TrackStatus.Recording)]
    public void Recording_statuses_count_as_in_progress_so_a_restart_requeues_them(TrackStatus status) =>
        Assert.True(new TrackRecord { VideoId = "x", OriginalTitle = "x", Status = status }.IsInProgress);
}

public class SpotifySearchPageTests
{
    private static SpotifySearchPage Page(string title, params string[] ids) =>
        new(title, ids.Select(id => new SpotifySearchResult(id, "t", ["a"])).ToList());

    private static readonly SpotifySearchPage Before = Page("Search for Daft+Punk | Spotify", "a", "b");
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(1), Later = SpotifySearchPage.SameResultsAfter + TimeSpan.FromSeconds(1);

    [Fact]
    public void New_results_under_a_new_title_are_ready_once_they_hold_still()
    {
        var now = Page("Search for Queen | Spotify", "c", "d");
        Assert.False(SpotifySearchPage.IsReady(Before, now, lastIds: null, false, Soon)); // just appeared
        Assert.True(SpotifySearchPage.IsReady(Before, now, lastIds: "c,d", false, Soon));
    }

    [Fact]
    public void The_previous_searchs_results_under_the_new_title_are_not_taken_at_once()
    {
        var stale = Page("Search for Queen | Spotify", "a", "b"); // retitled, not refilled yet
        Assert.False(SpotifySearchPage.IsReady(Before, stale, "a,b", false, Soon));
        Assert.True(SpotifySearchPage.IsReady(Before, stale, "a,b", false, Later)); // another query, same songs
        Assert.True(SpotifySearchPage.MaybePrevious(Before, stale, "Queen", false)); // …or Spotify never refilled it
        Assert.False(SpotifySearchPage.ProvesSearch(Before, stale)); // so a lost link gets time to show its message
    }

    [Fact]
    public void New_songs_or_the_same_search_again_are_this_searchs()
    {
        var now = Page("Search for Queen | Spotify", "c", "d");
        Assert.False(SpotifySearchPage.MaybePrevious(Before, now, "Queen", false));
        Assert.True(SpotifySearchPage.ProvesSearch(Before, now));
        Assert.False(SpotifySearchPage.MaybePrevious(Before, Before, "Daft Punk", sameQueryAsBefore: true));
        Assert.False(SpotifySearchPage.ProvesSearch(Before, Before));
    }

    [Fact]
    public void Without_a_window_before_only_a_page_titled_for_the_search_is_its()
    {
        Assert.False(SpotifySearchPage.MaybePrevious(null, Page("Search for Queen | Spotify", "c"), "Queen", false));
        Assert.True(SpotifySearchPage.MaybePrevious(null, Page("Search for Daft+Punk | Spotify", "c"), "Queen", false));
        Assert.False(SpotifySearchPage.ProvesSearch(null, Page("Search for Queen | Spotify", "c")));
    }

    [Fact]
    public void A_search_is_planned_as_the_same_one_again_when_spotify_already_shows_it()
    {
        Assert.Equal(("Daft Punk", true), SpotifySearchPage.Plan(Before, "Daft Punk", lastQuery: null, staleIds: null));
        Assert.Equal(("Queen", true), SpotifySearchPage.Plan(Before, "Queen", lastQuery: "Queen", staleIds: null));
        Assert.Equal(("Queen", false), SpotifySearchPage.Plan(Before, "Queen", lastQuery: "Daft Punk", staleIds: "x"));
    }

    [Fact]
    public void A_stale_search_is_searched_again_in_other_letter_case_so_spotify_reloads_it()
    {
        // The last search for Queen came back with Daft Punk's songs, and the page still lists them.
        var stale = Page("Search for Queen+Bohemian+Rhapsody | Spotify", "a", "b");
        Assert.Equal(("queen bohemian rhapsody", false), SpotifySearchPage.Plan(stale, "Queen Bohemian Rhapsody", "Queen Bohemian Rhapsody", "a,b"));
        var lower = Page("Search for queen+bohemian+rhapsody | Spotify", "a", "b");
        Assert.Equal(("QUEEN BOHEMIAN RHAPSODY", false), SpotifySearchPage.Plan(lower, "Queen Bohemian Rhapsody", "Queen Bohemian Rhapsody", "a,b"));
        // Another search on a page that still lists them: searched as is, and they aren't taken as its results.
        Assert.Equal(("Hozier", false), SpotifySearchPage.Plan(stale, "Hozier", "Queen Bohemian Rhapsody", "a,b"));
    }

    [Fact]
    public void The_same_search_again_is_taken_after_a_while()
    {
        Assert.False(SpotifySearchPage.IsReady(Before, Before, "a,b", sameQueryAsBefore: true, Soon));
        Assert.True(SpotifySearchPage.IsReady(Before, Before, "a,b", sameQueryAsBefore: true, Later));
    }

    [Fact]
    public void A_page_spotify_did_not_change_is_never_taken_for_another_search()
    {
        Assert.False(SpotifySearchPage.IsReady(Before, Before, "a,b", sameQueryAsBefore: false, Later));
    }

    [Fact]
    public void Without_a_window_before_the_search_results_are_taken_after_a_while()
    {
        var now = Page("Search for Queen | Spotify", "c");
        Assert.False(SpotifySearchPage.IsReady(null, now, "c", false, Soon));
        Assert.True(SpotifySearchPage.IsReady(null, now, "c", false, Later));
        Assert.False(SpotifySearchPage.IsReady(null, Page("Search for Queen | Spotify"), "", false, Later)); // no songs
    }

    [Fact]
    public void While_a_song_plays_the_search_box_tells_search_pages_apart()
    {
        // Spotify then titles every page with the song, so only the search box changes with the search.
        const string playing = "Motion Sickness • Phoebe Bridgers";
        var before = new SpotifySearchPage(playing, [new("a", "t", ["a"])], "Daft+Punk+Get+Lucky");
        var now = new SpotifySearchPage(playing, [new("c", "t", ["a"])], "Yumi+Zouma+In+Camera");
        Assert.True(now.IsSearchFor("Yumi Zouma In Camera"));
        Assert.True(SpotifySearchPage.ProvesSearch(before, now));
        Assert.True(SpotifySearchPage.IsReady(before, now, "c", false, Soon));
        // The same search, paused (titled for the page) or playing, is the same page.
        Assert.Equal(Page("Search for Yumi+Zouma+In+Camera | Spotify").Shows, now.Shows);
        // Off a search page the box is empty, and the title tells pages apart as before.
        Assert.Equal(playing, new SpotifySearchPage(playing, [], "").Shows);
    }

    [Fact]
    public void The_next_song_starting_doesnt_make_the_same_search_a_new_page()
    {
        var before = new SpotifySearchPage("Song A • X", [new("a", "t", ["a"])], "Queen");
        var now = new SpotifySearchPage("Song B • Y", [new("c", "t", ["a"])], "Queen");
        Assert.False(SpotifySearchPage.ProvesSearch(before, now));
        Assert.False(SpotifySearchPage.IsReady(before, now, "c", sameQueryAsBefore: true, Soon));
        Assert.True(SpotifySearchPage.IsReady(before, now, "c", sameQueryAsBefore: true, Later));
    }

    [Fact]
    public void Reloading_a_suspect_search_while_a_song_plays_reads_its_case_from_the_search_box()
    {
        var stale = new SpotifySearchPage("Song • Artist", [new("a", "t", ["a"]), new("b", "t", ["a"])], "queen+bohemian+rhapsody");
        Assert.Equal(("QUEEN BOHEMIAN RHAPSODY", false), SpotifySearchPage.Plan(stale, "Queen Bohemian Rhapsody", "Queen Bohemian Rhapsody", "a,b"));
    }

    [Theory] // as Spotify 1.312 titles them
    [InlineData("Search for Rick+Astley+Never+Gonna+Give+You+Up | Spotify", "Rick Astley Never Gonna Give You Up")]
    [InlineData("Search for Guns%2BN'%2BRoses%2BSweet%2BChild%2BO'%2BMine%2C%2B%26%2BBeyoncé%2B100% | Spotify", "Guns N' Roses Sweet Child O' Mine, & Beyoncé 100%")]
    [InlineData("Search for daft+punk | Spotify", "Daft Punk")]
    public void A_search_page_is_known_by_its_title(string title, string query) => Assert.True(Page(title).IsSearchFor(query));

    [Theory]
    [InlineData("Search for Daft+Punk+Get+Lucky | Spotify", "Daft Punk")]
    [InlineData("Listen to Random Access Memories - Album by Daft Punk | Spotify", "Daft Punk")]
    [InlineData("Spotify Free", "Daft Punk")]
    public void Another_page_is_not_the_search(string title, string query) => Assert.False(Page(title).IsSearchFor(query));
}
