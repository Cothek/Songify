namespace Songify.Core.Infrastructure;

/// <summary>
/// Tells a lost internet connection apart from a problem with one site or song, by asking Google's connectivity-check
/// page for an answer. Any answer at all counts as connected (HTTPS, so a captive portal can't fake one). Each check
/// opens a new connection, so it needs a working DNS server unless Windows still has the name cached; Songify itself
/// never looks that host up, so it rarely is.
/// </summary>
public sealed class InternetConnection : IDisposable
{
    private static readonly Uri Probe = new("https://connectivitycheck.gstatic.com/generate_204");
    private readonly HttpClient _http;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _timeout;

    /// <summary>Checks with its own client, so a pooled connection can't hide a DNS outage.</summary>
    public InternetConnection() : this(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.Zero }) { }

    internal InternetConnection(HttpMessageHandler handler, TimeSpan? pollInterval = null, TimeSpan? timeout = null)
    {
        _http = new HttpClient(handler);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(15);
        _timeout = timeout ?? TimeSpan.FromSeconds(10);
    }

    public async Task<bool> IsConnectedAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            using var response = await _http.GetAsync(Probe, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // closing Songify isn't a lost connection
        {
            if (ex is HttpRequestException or OperationCanceledException) return false;
            AppLog.Warn($"Couldn't check the internet connection: {ex.Message}");
            return true; // unknown: fail the song as usual rather than wait forever
        }
    }

    /// <summary>Returns once <see cref="IsConnectedAsync"/> is true, checking every poll interval.</summary>
    public async Task WaitUntilConnectedAsync(CancellationToken ct)
    {
        while (!await IsConnectedAsync(ct))
            await Task.Delay(_pollInterval, ct);
    }

    public void Dispose() => _http.Dispose();
}
