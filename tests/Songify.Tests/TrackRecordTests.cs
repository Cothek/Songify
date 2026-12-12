using Songify.Core.Models;

namespace Songify.Tests;

public class TrackRecordTests
{
    private static TrackRecord NewTrack() => new() { VideoId = "dQw4w9WgXcQ", OriginalTitle = "Song" };

    [Fact]
    public void Only_one_concurrent_claim_wins()
    {
        for (var round = 0; round < 200; round++)
        {
            var track = NewTrack();
            var wins = 0;
            Parallel.For(0, 8, _ => { if (track.TryClaim()) Interlocked.Increment(ref wins); });

            Assert.Equal(1, wins);
            Assert.Equal(TrackStatus.Matching, track.Status);
        }
    }

    [Fact]
    public void Status_order_groups_saved_songs_to_check_apart_from_saved_ones()
    {
        TrackRecord Track(TrackStatus status, bool review) => new() { VideoId = "x", OriginalTitle = "x", Status = status, NeedsReview = review };
        var saved = Track(TrackStatus.Done, false);
        var check = Track(TrackStatus.Done, true);
        var failed = Track(TrackStatus.Failed, true);
        var recording = Track(TrackStatus.Recording, true);

        Assert.True(recording.StatusOrder < saved.StatusOrder);
        Assert.True(saved.StatusOrder < check.StatusOrder);
        Assert.True(check.StatusOrder < failed.StatusOrder);

        var changed = new List<string?>();
        saved.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        saved.NeedsReview = true; // "Mark as checked" in reverse: the song moves to the other group
        Assert.Contains(nameof(TrackRecord.StatusOrder), changed);
        Assert.Equal(check.StatusOrder, saved.StatusOrder);
    }

    [Fact]
    public void Status_order_puts_songs_waiting_to_move_before_those_in_the_library()
    {
        TrackRecord Track(bool inRecordingFolder, bool review) =>
            new() { VideoId = "x", OriginalTitle = "x", Status = TrackStatus.Done, InRecordingFolder = inRecordingFolder, NeedsReview = review };
        int[] order = [Track(true, false).StatusOrder, Track(true, true).StatusOrder, Track(false, false).StatusOrder, Track(false, true).StatusOrder];
        Assert.Equal(order.Order(), order);
        Assert.Equal(4, order.Distinct().Count());
        Assert.True(order[^1] < new TrackRecord { VideoId = "x", OriginalTitle = "x", Status = TrackStatus.Failed }.StatusOrder);
    }

    [Fact]
    public void Only_a_saved_song_in_the_recording_folder_can_move_and_a_redo_resets_it()
    {
        var track = NewTrack();
        track.InRecordingFolder = true;
        Assert.False(track.CanMoveToLibrary); // not saved yet
        track.Status = TrackStatus.Done;
        Assert.True(track.CanMoveToLibrary);

        Assert.True(track.TryResetForRedo(skipSpotify: false));
        Assert.False(track.InRecordingFolder);
    }

    [Fact]
    public void Retry_only_resets_failed_tracks()
    {
        var done = NewTrack();
        done.Status = TrackStatus.Done;
        done.FilePath = @"C:\music\a.mp3";
        Assert.False(done.TryResetForRetry());
        Assert.Equal(@"C:\music\a.mp3", done.FilePath);

        var failed = NewTrack();
        failed.Status = TrackStatus.Failed;
        failed.Note = "boom";
        Assert.True(failed.TryResetForRetry());
        Assert.Equal(TrackStatus.Queued, failed.Status);
        Assert.Null(failed.Note);
    }

    [Theory]
    [InlineData(TrackStatus.Done, true)]
    [InlineData(TrackStatus.Failed, true)]
    [InlineData(TrackStatus.Queued, false)]
    [InlineData(TrackStatus.Recording, false)]
    public void Redo_resets_saved_and_failed_tracks_only(TrackStatus status, bool redone)
    {
        var track = NewTrack();
        track.Status = status;
        track.Source = TrackSource.Spotify;
        track.FilePath = @"C:\music\a.mp3";

        Assert.Equal(redone, track.TryResetForRedo(skipSpotify: true));

        Assert.Equal(redone ? TrackStatus.Queued : status, track.Status);
        Assert.Equal(redone ? null : @"C:\music\a.mp3", track.FilePath);
        Assert.Equal(redone, track.SkipSpotify);
    }

    [Fact]
    public void A_plain_redo_goes_back_to_spotify_and_try_again_keeps_skipping_it()
    {
        var track = NewTrack();
        track.Status = TrackStatus.Done;
        track.TryResetForRedo(skipSpotify: true);

        track.Status = TrackStatus.Failed;
        track.TryResetForRetry();
        Assert.True(track.SkipSpotify);

        track.Status = TrackStatus.Done;
        track.TryResetForRedo(skipSpotify: false);
        Assert.False(track.SkipSpotify);
    }
}
