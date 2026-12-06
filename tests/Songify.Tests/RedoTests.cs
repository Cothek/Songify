using Songify.Core.Infrastructure;
using Songify.Core.Models;
using Songify.Core.Processing;

namespace Songify.Tests;

public class RedoTests
{
    private const string Id = "abcdefghijk";

    /// <summary>Runs <paramref name="test"/> on a service whose library holds one saved song, with its file.</summary>
    private static Task WithSavedSong(Action<SongifyService, TrackRecord, string> test, Action<AppPaths>? after = null)
    {
        string file = "";
        return TempService.RunAsync("redo",
            paths =>
            {
                file = Path.Combine(paths.DataDir, "Daft Punk - Get Lucky.mp3");
                File.WriteAllText(file, "audio");
                JsonFile.Save(paths.LibraryFile, new List<TrackRecord>
                {
                    new()
                    {
                        VideoId = Id, OriginalTitle = "Daft Punk - Get Lucky", Status = TrackStatus.Done,
                        Source = TrackSource.Spotify, Title = "Get Lucky", FilePath = file,
                    },
                });
            },
            service =>
            {
                test(service, service.GetTracks().Single(), file);
                return Task.CompletedTask;
            },
            after);
    }

    [Fact]
    public Task A_redo_moves_the_file_away_first_then_queues_the_song() => WithSavedSong((service, track, file) =>
    {
        var recycled = new List<string>();

        Assert.True(service.Redo(track, skipSpotify: true, path => { recycled.Add(path); File.Delete(path); }));

        Assert.Equal([file], recycled);
        Assert.Equal(TrackStatus.Queued, track.Status);
        Assert.Null(track.FilePath);
    },
    // Still queued, and still skipping Spotify, after a restart.
    paths =>
    {
        var saved = JsonFile.Load<List<TrackRecord>>(paths.LibraryFile)!.Single();
        Assert.Equal(TrackStatus.Queued, saved.Status);
        Assert.True(saved.SkipSpotify);
    });

    [Fact]
    public Task A_song_that_is_queued_is_left_alone() => WithSavedSong((service, track, file) =>
    {
        track.Status = TrackStatus.Queued; // e.g. redone a moment ago

        Assert.False(service.Redo(track, skipSpotify: false, _ => Assert.Fail("not while queued")));
        Assert.Equal(file, track.FilePath);
    });

    [Fact]
    public Task A_file_that_cant_be_moved_leaves_the_song_as_it_was() => WithSavedSong((service, track, file) =>
    {
        Assert.Throws<IOException>(() => service.Redo(track, skipSpotify: false, _ => throw new IOException("open in a player")));

        Assert.Equal(TrackStatus.Done, track.Status);
        Assert.Equal(file, track.FilePath);
        Assert.Equal("Get Lucky", track.Title);
    });

    [Fact]
    public Task A_song_whose_file_is_gone_is_redone_without_moving_anything() => WithSavedSong((service, track, file) =>
    {
        File.Delete(file);

        Assert.True(service.Redo(track, skipSpotify: false, _ => Assert.Fail("nothing to move")));
        Assert.Equal(TrackStatus.Queued, track.Status);
    });
}
