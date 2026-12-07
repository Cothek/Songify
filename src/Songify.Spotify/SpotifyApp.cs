using System.Diagnostics;

namespace Songify.Spotify;

/// <summary>The Spotify desktop app's processes, and opening spotify: links in it.</summary>
internal static class SpotifyApp
{
    /// <summary>Opens a spotify: link (a track to play, a search…) in the app, starting it if needed.</summary>
    public static void Open(string uri) => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

    /// <summary>The main process's ID (the first started; the rest are its helpers), or null when Spotify isn't running.</summary>
    public static int? MainProcessId() => WithProcesses(processes => processes
        .Select(p => (p.Id, Start: StartTime(p)))
        .Where(p => p.Start is not null)
        .OrderBy(p => p.Start)
        .Select(p => (int?)p.Id)
        .FirstOrDefault());

    /// <summary>
    /// The top windows of Spotify's processes, the main process's first; none while it isn't running or is in the
    /// tray. Besides the main window there can be others (a helper process's "Spotify" window, such as its "not
    /// responding" dialog), so callers look for the one they need.
    /// </summary>
    public static IReadOnlyList<IntPtr> Windows() => WithProcesses(processes => processes
        .OrderBy(p => StartTime(p) ?? DateTime.MaxValue)
        .Select(p => p.MainWindowHandle)
        .Where(h => h != IntPtr.Zero)
        .ToList());

    private static T WithProcesses<T>(Func<Process[], T> read)
    {
        var processes = Process.GetProcessesByName("Spotify");
        try
        {
            return read(processes);
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    private static DateTime? StartTime(Process p)
    {
        try { return p.StartTime; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; } // exited
    }
}
