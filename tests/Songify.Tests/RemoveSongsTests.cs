using Songify.Core.Infrastructure;
using Songify.Core.Models;
using Songify.Core.Processing;
using Songify.Core.YouTube;

namespace Songify.Tests;

/// <summary>Songs leave the list when the user removes them, or removes their playlist; Songify still knows them.</summary>
public class RemoveSongsTests
{
    private const string Kept = "https://www.youtube.com/playlist?list=KEPT";
    private const string Gone = "https://www.youtube.com/playlist?list=GONE";

    private static TrackRecord Song(string id, string? playlist, TrackStatus status = TrackStatus.Done) =>
        new() { VideoId = id, OriginalTitle = $"Song {id}", PlaylistUrl = playlist, Status = status };

    /// <summary>Runs <paramref name="test"/> on a service with both playlists and one song from each, plus one from before playlists were noted.</summary>
    private static Task WithSongs(Action<SongifyService, Func<string, TrackRecord>> test, Action<AppPaths>? after = null) =>
        TempService.RunAsync("remove",
            paths =>
            {
                var settings = new AppSettings();
                settings.SetPlaylists([Kept, Gone]);
                JsonFile.Save(paths.SettingsFile, settings);
                JsonFile.Save(paths.LibraryFile, new List<TrackRecord>
                {
                    Song("keptkeptkep", Kept), Song("gonegonegon", Gone), Song("queuedqueue", Gone, TrackStatus.Queued),
                    Song("oldoldoldol", null),
                });
            },
            service =>
            {
                test(service, id => service.GetTracks().Single(t => t.VideoId == id));
                return Task.CompletedTask;
            },
            after);

    private static void RemovePlaylist(SongifyService service) => service.UpdateSettings(s => s.SetPlaylists([Kept]));

    [Fact]
    public Task Removing_a_playlist_takes_its_songs_off_the_list() => WithSongs((service, song) =>
    {
        Assert.All(service.GetTracks(), t => Assert.True(service.IsListed(t)));

        RemovePlaylist(service);

        Assert.False(service.IsListed(song("gonegonegon")));
        Assert.False(service.IsListed(song("queuedqueue")));
        Assert.False(service.TakeFromQueue(song("queuedqueue"))); // the workers set it aside
        Assert.True(service.IsListed(song("keptkeptkep")));
        Assert.True(service.IsListed(song("oldoldoldol")));
    });

    [Fact]
    public Task A_song_set_aside_is_queued_again_when_its_playlist_comes_back() => WithSongs((service, song) =>
    {
        RemovePlaylist(service);
        Assert.False(service.TakeFromQueue(song("queuedqueue")));
        Assert.False(service.Queue.TryRead(out _));

        service.UpdateSettings(s => s.SetPlaylists([Kept, Gone])); // even if no check finds it on the playlist

        Assert.True(service.Queue.TryRead(out var queued));
        Assert.Same(song("queuedqueue"), queued);
        Assert.True(service.TakeFromQueue(queued));
    });

    [Fact]
    public Task A_song_set_aside_is_queued_again_when_a_playlist_that_stays_has_it() => WithSongs((service, song) =>
    {
        RemovePlaylist(service);
        service.TakeFromQueue(song("queuedqueue"));

        service.TryAdd(new VideoEntry("queuedqueue", "Song", null, 200), Kept);

        Assert.True(service.Queue.TryRead(out var queued));
        Assert.Same(song("queuedqueue"), queued);
    });

    [Fact]
    public Task A_removed_song_is_not_queued_again() => WithSongs((service, song) =>
    {
        service.Remove(song("queuedqueue"));
        Assert.False(service.TakeFromQueue(song("queuedqueue")));

        service.UpdateSettings(s => s.SetPlaylists([Gone]));
        service.UpdateSettings(s => s.SetPlaylists([Kept, Gone]));
        service.TryAdd(new VideoEntry("queuedqueue", "Song", null, 200), Kept);

        Assert.False(service.Queue.TryRead(out _));
    });

    [Fact]
    public Task A_playlist_link_matches_whatever_its_case() => WithSongs((service, song) =>
    {
        service.UpdateSettings(s => s.SetPlaylists([Kept.ToUpperInvariant()]));

        Assert.True(service.IsListed(song("keptkeptkep")));
        Assert.False(service.IsListed(song("gonegonegon")));
    });

    [Fact]
    public Task Adding_the_playlist_again_brings_its_songs_back_without_adding_them_twice() => WithSongs((service, song) =>
    {
        RemovePlaylist(service);
        service.UpdateSettings(s => s.SetPlaylists([Kept, Gone]));

        Assert.False(service.TryAdd(new VideoEntry("gonegonegon", "Song", null, 200), Gone));
        Assert.True(service.IsListed(song("gonegonegon")));
        Assert.Equal(4, service.GetTracks().Count);
    });

    [Fact]
    public Task A_song_also_on_a_playlist_that_stays_moves_to_it() => WithSongs((service, song) =>
    {
        RemovePlaylist(service);

        Assert.False(service.TryAdd(new VideoEntry("gonegonegon", "Song", null, 200), Kept));

        Assert.Equal(Kept, song("gonegonegon").PlaylistUrl);
        Assert.True(service.IsListed(song("gonegonegon")));
    });

    [Fact]
    public Task A_song_whose_playlist_stays_does_not_move() => WithSongs((service, song) =>
    {
        service.TryAdd(new VideoEntry("keptkeptkep", "Song", null, 200), Gone);

        Assert.Equal(Kept, song("keptkeptkep").PlaylistUrl);
    });

    [Fact]
    public Task A_removed_song_stays_off_the_list_and_is_not_saved() => WithSongs((service, song) =>
    {
        var queued = song("queuedqueue");

        Assert.True(service.Remove(queued));

        Assert.False(service.IsListed(queued));
        Assert.False(queued.TryClaim()); // no worker takes it
        Assert.False(service.TryAdd(new VideoEntry("queuedqueue", "Song", null, 200), Gone)); // still on the playlist
        Assert.False(service.IsListed(queued));
    },
    // Also after a restart.
    paths => Assert.True(JsonFile.Load<List<TrackRecord>>(paths.LibraryFile)!.Single(t => t.VideoId == "queuedqueue").Removed));

    [Fact]
    public Task A_song_being_saved_is_not_removed() => WithSongs((service, song) =>
    {
        var track = song("keptkeptkep");
        track.Status = TrackStatus.Downloading;

        Assert.False(service.Remove(track));
        Assert.True(service.IsListed(track));
    });

    [Fact]
    public Task A_song_waiting_to_record_can_be_removed() => WithSongs((service, song) =>
    {
        var track = song("keptkeptkep");
        track.Status = TrackStatus.WaitingToRecord; // the recorder sees it's no longer wanted

        Assert.True(service.Remove(track));
        Assert.False(service.IsListed(track));
    });
}
