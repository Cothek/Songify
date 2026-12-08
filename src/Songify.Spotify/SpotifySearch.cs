using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Songify.Core.Infrastructure;
using Songify.Core.Spotify;

namespace Songify.Spotify;

/// <summary>
/// Searches in the Spotify desktop app (<c>spotify:search:…</c>) and reads the songs it lists through UI Automation:
/// each row of a result list has a title link carrying the track ID and links to its artists. Spotify ranks them; the
/// caller picks one. Opening the search brings Spotify's window to the front. Runs one search at a time (the recorder's).
/// </summary>
internal static partial class SpotifySearch
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static string? _lastQuery;
    /// <summary>The songs of the last search when they may have been an earlier page's (see <see cref="SpotifySearchPage.Plan"/>).</summary>
    private static string? _staleIds;

    /// <summary>
    /// The songs Spotify lists for <paramref name="query"/>; empty when its search page has none. Throws
    /// <see cref="SpotifyRecordingException"/> (<see cref="SpotifyFailure.NotResponding"/>) when Spotify is hung, didn't
    /// take the search, or its page couldn't be read, so a Spotify that is stuck or changed how it shows results isn't
    /// taken for one that lacks every song. <c>MaybePrevious</c>: the songs are the ones the page showed before this
    /// search (another query with the same results, or Spotify still showing the last ones), so not finding the song
    /// in them doesn't mean Spotify lacks it.
    /// </summary>
    public static async Task<(IReadOnlyList<SpotifySearchResult> Results, bool MaybePrevious)> SearchAsync(string query, CancellationToken ct)
    {
        await SpotifyApp.WaitUntilRespondingAsync(ct);
        var opened = Stopwatch.StartNew();
        var before = await ReadAsync(opened, ct);
        // sameQuery also when Spotify already shows this search (from before Songify started): the page won't change.
        var (search, sameQuery) = SpotifySearchPage.Plan(before, query, _lastQuery, _staleIds);
        var link = SpotifyApp.Open("spotify:search:" + Uri.EscapeDataString(search));
        opened.Restart(); // a slow read before it doesn't shorten the wait for the results
        var lost = new SpotifyRecordingException(SpotifyFailure.NotResponding, "Spotify didn't respond to the search.");

        SpotifySearchPage? now = null; // the last page read (a read can fail, and the last one often comes too late)
        string? lastIds = null;
        // Since when (and until when) the reads in a row have shown this search's page without songs.
        TimeSpan? emptyFrom = null, emptyTo = null;
        while (opened.Elapsed < Timeout)
        {
            await Task.Delay(Poll, ct);
            if (link.Failed()) throw lost;
            var read = await ReadAsync(opened, ct);
            if (read is null) { lastIds = null; continue; }
            now = read;
            if (now.Results.Count == 0 && now.IsSearchFor(query)) (emptyFrom, emptyTo) = (emptyFrom ?? opened.Elapsed, opened.Elapsed);
            else emptyFrom = emptyTo = null;
            if (SpotifySearchPage.IsReady(before, now, lastIds, sameQuery, opened.Elapsed))
            {
                if (!SpotifySearchPage.ProvesSearch(before, now))
                {
                    // The page could be the one from before a link Spotify never got: give that link time to show its message.
                    var left = SpotifyApp.LinkLostWithin - opened.Elapsed;
                    if (left > TimeSpan.Zero) await Task.Delay(left, ct);
                    if (link.Failed()) throw lost;
                }
                _lastQuery = query;
                var maybePrevious = SpotifySearchPage.MaybePrevious(before, now, query, sameQuery);
                // Kept until a search ends (not when one throws), so the song's retry knows the page is suspect.
                _staleIds = maybePrevious ? now.Ids : null;
                if (maybePrevious) AppLog.Info($"Spotify search for \"{query}\" may list an earlier page's songs: before {Describe(before)}, now {Describe(now)}");
                return (now.Results, maybePrevious);
            }
            lastIds = now.Ids;
        }

        // This search's page stayed without songs (it fills in within seconds): Spotify doesn't have it. Not from one
        // read, which can be of a page still loading, before a Spotify that stopped answering.
        if (emptyTo - emptyFrom >= SpotifySearchPage.SameResultsAfter)
        {
            _lastQuery = query;
            _staleIds = null;
            return ([], false);
        }
        AppLog.Warn($"Spotify search for \"{query}\" didn't settle: before {Describe(before)}, last read {Describe(now)}");
        throw new SpotifyRecordingException(SpotifyFailure.NotResponding, "Couldn't read Spotify's search results.");
    }

    private static string Describe(SpotifySearchPage? page) =>
        page is null ? "unreadable"
        : string.IsNullOrEmpty(page.SearchBox) ? $"\"{page.Title}\" ({page.Results.Count} songs)"
        : $"\"{page.Shows}\" titled \"{page.Title}\" ({page.Results.Count} songs)";

    /// <summary>The page now; null while it isn't there, changes under us, or Spotify doesn't answer in time.</summary>
    private static async Task<SpotifySearchPage?> ReadAsync(Stopwatch opened, CancellationToken ct)
    {
        var left = Timeout - opened.Elapsed;
        if (left <= TimeSpan.Zero) return null;
        // Spotify answers UI Automation on its UI thread: a read still running (Spotify is slow) is waited for, never
        // joined by another, so a busy Spotify isn't swamped until it hangs.
        // One that finished after its waiter gave up is an old page: read again.
        if (_reading is { IsCompleted: true }) _reading = null;
        var reading = _reading ??= Task.Run(TryRead, CancellationToken.None);
        try
        {
            // A hung Spotify must not hold up the recorder or closing Songify (the read itself can't be stopped).
            return await reading.WaitAsync(left, ct);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            if (reading.IsCompleted) _reading = null;
        }
    }

    private static Task<SpotifySearchPage?>? _reading;
    /// <summary>A page listing songs had no search box (another Spotify version or layout): see <see cref="SpotifySearchPage"/>.</summary>
    public static bool SearchBoxMissing { get; private set; }

    private static SpotifySearchPage? TryRead()
    {
        try
        {
            var page = SpotifyApp.Windows().Select(SpotifyApp.Page).FirstOrDefault(d => d is not null);
            if (page is null) return null;

            // Each result list comes back whole in one call: asking per row and per link (hundreds of calls) kept
            // Spotify's UI thread so busy that it stopped responding.
            var cache = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Automation.ControlViewCondition, AutomationElementMode = AutomationElementMode.None };
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.NameProperty);
            cache.Add(ValuePattern.ValueProperty);
            cache.Add(AutomationElement.IsTextPatternAvailableProperty);
            AutomationElementCollection found;
            using (cache.Activate())
                found = page.FindAll(TreeScope.Descendants, new OrCondition(Is(ControlType.DataGrid), Is(ControlType.ComboBox)));

            // The search box: the combo box you type in (the others, such as the library's sort, are buttons). Its name
            // ("What do you want to play?") is translated, so it isn't looked for.
            var searchBox = found.Cast<AutomationElement>()
                .Where(e => e.Cached.ControlType == ControlType.ComboBox && e.GetCachedPropertyValue(AutomationElement.IsTextPatternAvailableProperty) is true)
                .Select(e => e.GetCachedPropertyValue(ValuePattern.ValueProperty) as string)
                .FirstOrDefault();
            var results = new List<SpotifySearchResult>();
            foreach (AutomationElement grid in found)
            {
                if (grid.Cached.ControlType != ControlType.DataGrid) continue;
                foreach (AutomationElement row in grid.CachedChildren)
                {
                    var links = Links(row).Select(l => (l.Cached.Name, Url: l.GetCachedPropertyValue(ValuePattern.ValueProperty) as string)).ToList();
                    var title = links.FirstOrDefault(l => l.Url is not null && TrackLink().IsMatch(l.Url));
                    if (title.Url is null) continue; // a playlist, an artist, a video…
                    var artists = links
                        .Where(l => l.Url?.Contains("/artist/", StringComparison.Ordinal) == true)
                        .Select(l => l.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct()
                        .ToList();
                    results.Add(new SpotifySearchResult(TrackLink().Match(title.Url).Groups[1].Value, title.Name, artists));
                }
            }
            if (searchBox is null && results.Count > 0 && !SearchBoxMissing)
            {
                // Then searches only settle while nothing plays (the title tells the pages apart): a changed Spotify.
                SearchBoxMissing = true;
                AppLog.Info("Spotify's search box wasn't found on a page listing songs");
            }
            return new SpotifySearchPage(page.Current.Name, results, searchBox);
        }
        catch (Exception ex) when (SpotifyApp.IsBusy(ex))
        {
            return null; // Spotify re-rendered the page while it was being read, or is busy
        }
    }

    /// <summary>The links under <paramref name="element"/>, from its cached subtree.</summary>
    private static IEnumerable<AutomationElement> Links(AutomationElement element)
    {
        foreach (AutomationElement child in element.CachedChildren)
        {
            if (child.Cached.ControlType == ControlType.Hyperlink) yield return child;
            foreach (var link in Links(child)) yield return link;
        }
    }

    private static PropertyCondition Is(ControlType type) => new(AutomationElement.ControlTypeProperty, type);

    [GeneratedRegex(@"/track/([A-Za-z0-9]{22})(?:[/?#]|$)")]
    private static partial Regex TrackLink();
}
