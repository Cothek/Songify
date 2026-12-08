namespace Songify.Core.Spotify;

/// <summary>
/// What the Spotify app's page showed when read: its title, the text in its search box (empty off a search page; null
/// when the box wasn't found, say in another Spotify version or layout), and the songs listed on it. While a song
/// plays, Spotify titles every page with the song ("Song • Artist") instead of the page ("Search for …"), so the
/// search box tells search pages apart then.
/// </summary>
public sealed record SpotifySearchPage(string Title, IReadOnlyList<SpotifySearchResult> Results, string? SearchBox = null)
{
    private const string TitlePrefix = "Search for ", TitleSuffix = " | Spotify";

    public string Ids => string.Join(",", Results.Select(r => r.Id));

    /// <summary>What tells this page from another: the search it shows, else its title.</summary>
    public string Shows => ShownQuery is { } query ? TitlePrefix + query : Title;

    /// <summary>
    /// Whether this is the search page for <paramref name="query"/>. Spotify shows the query URL-encoded, spaces as "+",
    /// sometimes twice ("Guns%2BN'%2BRoses"): in the search box, and while nothing plays in the title "Search for …".
    /// </summary>
    public bool IsSearchFor(string query) =>
        ShownQuery is { } shown && string.Equals(shown, query.Replace('+', ' '), StringComparison.OrdinalIgnoreCase);

    /// <summary>The query a search page shows, decoded; null for another page.</summary>
    private string? ShownQuery
    {
        get
        {
            string shown;
            if (!string.IsNullOrEmpty(SearchBox)) shown = SearchBox;
            else if (Title.StartsWith(TitlePrefix, StringComparison.Ordinal))
            {
                shown = Title[TitlePrefix.Length..];
                if (shown.EndsWith(TitleSuffix, StringComparison.Ordinal)) shown = shown[..^TitleSuffix.Length];
            }
            else return null;
            for (var i = 0; i < 3; i++)
            {
                var decoded = Uri.UnescapeDataString(shown);
                if (decoded == shown) break;
                shown = decoded;
            }
            return shown.Replace('+', ' ');
        }
    }

    /// <summary>
    /// What to search for to get <paramref name="query"/>'s results, given the page <paramref name="before"/> it, and
    /// whether that page is expected to stay as it is (the same search again; see <see cref="IsReady"/>).
    /// <paramref name="staleIds"/>: the songs of a search taken for an earlier page's (<see cref="MaybePrevious"/>).
    /// While the page still lists them, it's not trusted; and as Spotify doesn't search again for what it already
    /// shows, the query then goes in other letter case (Spotify's search ignores case). A query without letters that
    /// change case (digits, CJK) can't be reloaded that way: it stays suspect, and the recorder's retry limits apply.
    /// </summary>
    public static (string Search, bool SameQuery) Plan(SpotifySearchPage? before, string query, string? lastQuery, string? staleIds)
    {
        if (before is null || staleIds is null || before.Ids != staleIds)
            return (query, query == lastQuery || before?.IsSearchFor(query) == true);
        if (!before.IsSearchFor(query)) return (query, false);
        var lower = query.ToLowerInvariant();
        return (before.ShownQuery == lower.Replace('+', ' ') ? query.ToUpperInvariant() : lower, false);
    }

    /// <summary>Results that look like the previous page's are taken as this search's after this long.</summary>
    public static readonly TimeSpan SameResultsAfter = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Whether <paramref name="now"/> shows this search's results. Spotify shows the new search at once (see
    /// <see cref="Shows"/>) but fills the page in steps, showing the previous page's songs for a while, so the songs must
    /// have held still since the last read (<paramref name="lastIds"/>). A new page with new songs is ready at once.
    /// After a while, also songs on a new page that look like the previous search's (another query, same songs), the
    /// same query again (same page and songs), or a page that couldn't be read before the search
    /// (<paramref name="before"/> null: no window yet).
    /// </summary>
    public static bool IsReady(SpotifySearchPage? before, SpotifySearchPage now, string? lastIds, bool sameQueryAsBefore, TimeSpan elapsed)
    {
        if (now.Results.Count == 0 || now.Ids != lastIds) return false;
        if (ProvesSearch(before, now)) return true;
        var newPage = before is not null && now.Shows != before.Shows;
        return elapsed > SameResultsAfter && (newPage || sameQueryAsBefore || before is null);
    }

    /// <summary>
    /// Whether the songs of a ready page (<see cref="IsReady"/>) may not be this search's: they're the ones the page
    /// showed before another query (Spotify may have kept showing them), or, unread before, the page isn't the search for
    /// <paramref name="query"/>. Not finding the song in them then doesn't mean Spotify lacks it.
    /// </summary>
    public static bool MaybePrevious(SpotifySearchPage? before, SpotifySearchPage now, string query, bool sameQueryAsBefore) =>
        before is null ? !now.IsSearchFor(query) : !sameQueryAsBefore && now.Ids == before.Ids;

    /// <summary>
    /// Whether a ready page proves Spotify took the search: a new page (see <see cref="Shows"/>) with new songs. Any
    /// other page could also be what Spotify showed before a link it never got.
    /// </summary>
    public static bool ProvesSearch(SpotifySearchPage? before, SpotifySearchPage now) =>
        before is not null && now.Shows != before.Shows && now.Ids != before.Ids;
}
