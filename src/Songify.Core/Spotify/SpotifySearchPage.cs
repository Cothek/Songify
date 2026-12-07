namespace Songify.Core.Spotify;

/// <summary>What the Spotify app's page showed when read: its title ("Search for …") and the songs listed on it.</summary>
public sealed record SpotifySearchPage(string Title, IReadOnlyList<SpotifySearchResult> Results)
{
    public string Ids => string.Join(",", Results.Select(r => r.Id));

    /// <summary>Results that look like the previous page's are taken as this search's after this long.</summary>
    public static readonly TimeSpan SameResultsAfter = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Whether <paramref name="now"/> shows this search's results. Spotify retitles the page at once but fills it in
    /// steps, showing the previous page's songs for a while, so the songs must have held still since the last read
    /// (<paramref name="lastIds"/>). A new title with new songs is ready at once. After a while, also songs on a new
    /// page that look like the previous search's (another query, same songs), the same query again (same title and
    /// songs), or a page that couldn't be read before the search (<paramref name="before"/> null: no window yet).
    /// </summary>
    public static bool IsReady(SpotifySearchPage? before, SpotifySearchPage now, string? lastIds, bool sameQueryAsBefore, TimeSpan elapsed)
    {
        if (now.Results.Count == 0 || now.Ids != lastIds) return false;
        var newPage = before is not null && now.Title != before.Title;
        if (newPage && now.Ids != before!.Ids) return true;
        return elapsed > SameResultsAfter && (newPage || sameQueryAsBefore || before is null);
    }
}
