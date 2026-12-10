namespace Songify.Core.Spotify;

/// <summary>The song's length as Spotify's "now playing" reports it while the song plays.</summary>
public static class ReportedLength
{
    /// <summary>
    /// The length after one more read of the song (<paramref name="endSeconds"/> and <paramref name="positionSeconds"/>
    /// from it); 0 while none is known. At a track change Spotify reports the next track's length a moment before its
    /// title: for one read the song's own title (still "playing") comes with the next track's length and the position
    /// back at 0 (seen: "Like A Tree", 3:09, read as 4:43, the next song's length). So after the song's first read,
    /// only a read from inside the song counts.
    /// </summary>
    public static double Update(double reportedSeconds, double endSeconds, double positionSeconds) =>
        endSeconds > 0 && (reportedSeconds == 0 || positionSeconds > 1) ? endSeconds : reportedSeconds;
}
