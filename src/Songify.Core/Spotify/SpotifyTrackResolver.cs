using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Songify.Core.Infrastructure;
using Songify.Core.Matching;
using Songify.Core.Models;
using Songify.Core.YouTube;
using static Songify.Core.Infrastructure.JsonValues;

namespace Songify.Core.Spotify;

public sealed record SpotifyMatch(SpotifyTrack Track, double Score);

/// <summary>
/// Picks the song from the Spotify app's search results (see <see cref="ISpotifyRecorder"/>): the results give titles
/// and artists, and Spotify's public track page adds the length, year and cover, so the version matching the video's
/// length wins ("Get Lucky" the radio edit, not the 6-minute album version).
/// </summary>
public sealed partial class SpotifyTrackResolver(HttpClient http)
{
    /// <summary>Results whose track page is read; Spotify ranks the likely ones first.</summary>
    private const int Shortlist = 5;
    /// <summary>A result scored without its length may still reach the minimum once the length is known.</summary>
    private static readonly double LengthLeeway = TrackMatcher.MaxDurationGain;
    private const double SameTitleThreshold = 0.8;

    /// <summary>The best result scoring at least <paramref name="minScore"/>, or null when Spotify doesn't have the song.</summary>
    public async Task<SpotifyMatch?> ChooseAsync(
        ParsedTitle song, int? durationSeconds, double minScore, IReadOnlyList<SpotifySearchResult> results, CancellationToken ct)
    {
        var shortlist = results
            .DistinctBy(r => r.Id)
            .Select(r => (Result: r, Score: TrackMatcher.Score(song, null, ForScoring(r.Title, r.Artists, null))))
            .Where(c => c.Score >= minScore - LengthLeeway)
            .OrderByDescending(c => c.Score) // stable: Spotify's ranking breaks ties
            .Take(Shortlist)
            .ToList();

        SpotifyMatch? best = null;
        foreach (var (result, rowScore) in shortlist)
        {
            var details = await DetailsAsync(result.Id, ct);
            if (details is { Playable: false }) continue; // not available here
            var track = details?.Track ?? new SpotifyTrack(result.Id, result.Title, result.Artists, null, null, null);
            var score = details is null ? rowScore
                : TrackMatcher.Score(song, durationSeconds, ForScoring(track.Title, track.Artists, track.DurationSeconds));
            if (score >= minScore && (best is null || score > best.Score)) best = new SpotifyMatch(track, score);
        }
        return best;
    }

    private static MusicTrack ForScoring(string title, IReadOnlyList<string> artists, int? durationSeconds) =>
        new("", title, string.Join(", ", artists), artists.FirstOrDefault() ?? "", null, durationSeconds, null);

    /// <summary>
    /// The track's details from its public embed page, or null if they can't be read: the song is then chosen
    /// without its length rather than not at all.
    /// </summary>
    private async Task<(SpotifyTrack Track, bool Playable)?> DetailsAsync(string id, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await http.GetAsync($"https://open.spotify.com/embed/track/{id}", timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            response.EnsureSuccessStatusCode();
            var details = ParseEmbed(await response.Content.ReadAsStringAsync(timeout.Token));
            if (details is null) AppLog.Warn($"Spotify's track page for {id} has no details Songify can read");
            return details;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            AppLog.Warn($"Couldn't read Spotify's track page for {id} ({ex.Message})");
            return null;
        }
    }

    /// <summary>The track in an embed page's data (<c>__NEXT_DATA__</c>), and whether it plays here.</summary>
    public static (SpotifyTrack Track, bool Playable)? ParseEmbed(string html)
    {
        var data = NextData().Match(html);
        if (!data.Success) return null;
        try
        {
            return ParseEntity(JsonNode.Parse(data.Groups[1].Value)?["props"]?["pageProps"]?["state"]?["data"]?["entity"]);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) // not JSON, or shaped differently
        {
            return null;
        }
    }

    private static (SpotifyTrack Track, bool Playable)? ParseEntity(JsonNode? entity)
    {
        var uri = Text(entity, "uri");
        var title = Text(entity, "name") ?? Text(entity, "title");
        var artists = (entity?["artists"] as JsonArray ?? []).Select(a => Text(a, "name")).OfType<string>().ToList();
        if (uri is null || !uri.StartsWith("spotify:track:", StringComparison.Ordinal) || title is null || artists.Count == 0)
            return null;

        var cover = (entity?["visualIdentity"]?["image"] as JsonArray ?? [])
            .Select(i => (Url: Text(i, "url"), Width: Number(i, "maxWidth") ?? 0))
            .Where(i => i.Url is not null)
            .OrderByDescending(i => i.Width)
            .Select(i => i.Url)
            .FirstOrDefault();
        var duration = Number(entity, "duration") is double ms ? (int?)Math.Round(ms / 1000) : null;
        var track = new SpotifyTrack(uri["spotify:track:".Length..], title, artists,
            ReleaseYear.FromDate(Text(entity?["releaseDate"], "isoString")), duration, cover);
        var playable = entity?["isPlayable"] is not JsonValue p || !p.TryGetValue<bool>(out var plays) || plays;
        return (track, playable);
    }

    /// <summary>
    /// True when what Spotify reports as playing is <paramref name="track"/>. Spotify's app and its track page can
    /// word a title differently ("Song - Radio Edit" vs "Song (Radio Edit)"), so compare core titles and lead artists.
    /// </summary>
    public static bool IsSameSong(SpotifyTrack track, string? playingTitle, string? playingArtist)
    {
        if (string.IsNullOrWhiteSpace(playingTitle) || !IsSameTitle(track.Title, playingTitle)) return false;
        return string.IsNullOrWhiteSpace(playingArtist)
               || TrackMatcher.ArtistSimilarity(track.Artist, playingArtist) >= SameTitleThreshold
               || TrackMatcher.ArtistSimilarity(playingArtist, track.Artist) >= SameTitleThreshold;
    }

    /// <summary>Same song title, ignoring "(feat. …)", "- Radio Edit" and similar suffixes.</summary>
    private static bool IsSameTitle(string a, string b) =>
        TextMatch.Similarity(TextMatch.CoreTitle(a), TextMatch.CoreTitle(b)) >= SameTitleThreshold;

    [GeneratedRegex("""<script id="__NEXT_DATA__" type="application/json">(.+?)</script>""", RegexOptions.Singleline)]
    private static partial Regex NextData();
}
