using System.Diagnostics;
using System.Net;
using Songify.Core.Infrastructure;
using Songify.Core.Models;
using Songify.Core.Processing;

namespace Songify.Tests;

public class ConnectionLossTests
{
    private static TrackRecord Claimed() =>
        new() { VideoId = "abcdefghijk", OriginalTitle = "Daft Punk - Get Lucky", Status = TrackStatus.Matching };

    private static InternetConnection Connection(Func<int, HttpResponseMessage> probe) =>
        new(new FakeHttp(probe), pollInterval: TimeSpan.FromMilliseconds(1));

    private static Func<Task<int>> Failing => () => throw new InvalidOperationException("Spotify song lookup failed (No such host is known.)");

    [Fact]
    public async Task A_failure_while_connected_fails_only_that_song()
    {
        var track = Claimed();
        var requeued = 0;

        await SongifyService.RunAsync(track, Failing, Connection(_ => new(HttpStatusCode.NoContent)), () => requeued++, default);

        Assert.Equal(TrackStatus.Failed, track.Status);
        Assert.StartsWith("Spotify song lookup failed", track.Note);
        Assert.Equal(0, requeued);
    }

    [Fact]
    public async Task A_failure_while_offline_waits_for_the_connection_then_goes_back_in_the_queue()
    {
        var track = Claimed();
        var requeued = 0;
        var waiting = new List<(TrackStatus, string?)>();
        var internet = Connection(call =>
        {
            if (call == 0) throw new HttpRequestException("No such host is known.");
            if (call < 3)
            {
                waiting.Add((track.Status, track.Note));
                throw new HttpRequestException("No such host is known.");
            }
            return new(HttpStatusCode.NoContent);
        });

        await SongifyService.RunAsync(track, Failing, internet, () => requeued++, default);

        Assert.Equal([(TrackStatus.Queued, SongifyService.OfflineNote), (TrackStatus.Queued, SongifyService.OfflineNote)], waiting);
        Assert.Equal(1, requeued);
        Assert.Equal(TrackStatus.Queued, track.Status);
        Assert.Null(track.Note);
    }

    [Fact]
    public async Task Closing_songify_while_waiting_leaves_the_song_queued_without_the_note()
    {
        var track = Claimed();
        using var closing = new CancellationTokenSource();
        var internet = Connection(call =>
        {
            if (call == 2) closing.Cancel(); // while waiting
            throw new HttpRequestException("No such host is known.");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SongifyService.RunAsync(track, Failing, internet, () => Assert.Fail("not requeued"), closing.Token));

        Assert.Equal(TrackStatus.Queued, track.Status);
        Assert.Null(track.Note);
    }

    [Fact]
    public async Task Any_answer_from_youtube_counts_as_connected()
    {
        Assert.True(await Connection(_ => new(HttpStatusCode.InternalServerError)).IsConnectedAsync(default));
        Assert.False(await Connection(_ => throw new HttpRequestException("No such host is known.")).IsConnectedAsync(default));
        Assert.False(await Connection(_ => throw new OperationCanceledException()).IsConnectedAsync(default));
    }

    [Fact]
    public async Task No_answer_in_time_counts_as_not_connected()
    {
        using var internet = new InternetConnection(new Hanging(), timeout: TimeSpan.FromMilliseconds(50));
        Assert.False(await internet.IsConnectedAsync(default));
    }

    [Fact]
    public async Task An_unexpected_error_from_the_check_fails_the_song_as_usual()
    {
        var track = Claimed();

        await SongifyService.RunAsync(track, Failing, Connection(_ => throw new InvalidDataException("bad proxy")), () => Assert.Fail("not requeued"), default);

        Assert.Equal(TrackStatus.Failed, track.Status);
    }

    /// <summary>Never answers; only its token ends the request.</summary>
    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new UnreachableException();
        }
    }
}
