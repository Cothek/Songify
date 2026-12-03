using CommunityToolkit.Mvvm.ComponentModel;

namespace Songify.App;

/// <summary>A row in the sidebar's playlist list: a playlist, or "All songs" (no link).</summary>
public sealed partial class PlaylistItem(string? url, string name) : ObservableObject
{
    /// <summary>The playlist link; null for "All songs".</summary>
    public string? Url { get; } = url;

    public bool CanRemove => Url is not null;

    [ObservableProperty] private string _name = name;

    /// <summary>Song count and what's happening, e.g. "42 songs · 2 to check".</summary>
    [ObservableProperty] private string _details = "";

    /// <summary>The link without "https://www.", shown until YouTube reports the playlist's name.</summary>
    public static string NameFromUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase) + uri.PathAndQuery
            : url;

    // What screen readers announce for the row.
    public override string ToString() => $"{Name}, {Details}";
}
