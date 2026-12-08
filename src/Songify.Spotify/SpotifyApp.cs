using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Songify.Core.Infrastructure;
using Songify.Core.Spotify;

namespace Songify.Spotify;

/// <summary>The Spotify desktop app's processes, and opening spotify: links in it.</summary>
internal static partial class SpotifyApp
{
    /// <summary>How long a hung Spotify gets to recover before this attempt gives up on it.</summary>
    private static readonly TimeSpan RecoverTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Spotify's main window, also while it's hidden in the tray.</summary>
    private const string MainWindowClass = "Chrome_WidgetWin_1";
    /// <summary>A Windows message box, such as "The Spotify application is not responding…".</summary>
    private const string DialogClass = "#32770";
    /// <summary>A link Spotify didn't take shows its "not responding" message within this (about 5.6 s measured).</summary>
    public static readonly TimeSpan LinkLostWithin = TimeSpan.FromSeconds(7);

    /// <summary>
    /// Opens a spotify: link (a track to play, a search…) in the app, starting it if needed. The link starts another
    /// Spotify.exe that hands it to the running one; when that one doesn't answer within about 5 s, the new one
    /// shows "The Spotify application is not responding. Would you like to force it to close?" and the link is lost.
    /// Call <see cref="WaitUntilRespondingAsync"/> first, and watch <see cref="OpenedLink.Failed"/>.
    /// </summary>
    public static OpenedLink Open(string uri)
    {
        var before = ProcessIds();
        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();
        return new OpenedLink(before);
    }

    /// <summary>A link opened by <see cref="Open"/>.</summary>
    public sealed class OpenedLink(IReadOnlySet<int> processesBefore)
    {
        /// <summary>
        /// Whether the link's Spotify.exe gave up handing it over and shows its "not responding" message. That process
        /// is ended, as answering No would (Yes would force-close Spotify): unattended, they'd pile up, one per song.
        /// </summary>
        public bool Failed()
        {
            var failed = false;
            var main = MainProcessId(); // when the link started Spotify, its own message boxes aren't the link's
            foreach (var (window, processId) in TopWindows())
            {
                if (processesBefore.Contains(processId) || processId == main || !IsWindowVisible(window) || ClassName(window) != DialogClass) continue;
                failed = true;
                EndProcess(processId);
            }
            return failed;
        }
    }

    /// <summary>
    /// Waits until Spotify's main window answers again (at once while it responds or isn't running), even while it's
    /// hidden in the tray. Throws <see cref="SpotifyFailure.NotResponding"/> when it doesn't recover in time.
    /// </summary>
    public static async Task WaitUntilRespondingAsync(CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        // Each check can take seconds and can't be stopped: closing Songify doesn't wait for it.
        while (!await Task.Run(IsResponding, CancellationToken.None).WaitAsync(ct))
        {
            if (waited.Elapsed > RecoverTimeout)
                throw new SpotifyRecordingException(SpotifyFailure.NotResponding, "Spotify isn't responding.");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        if (waited.Elapsed > TimeSpan.FromSeconds(1)) AppLog.Info($"Spotify responded again after {waited.Elapsed.TotalSeconds:0} s");
    }

    private static bool IsResponding() =>
        TopWindows().Where(w => ClassName(w.Window) == MainWindowClass).All(w => Answers(w.Window));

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

    /// <summary>The web page shown in <paramref name="window"/>; null for another window (a dialog) or one that just closed.</summary>
    public static AutomationElement? Page(IntPtr window)
    {
        try
        {
            return AutomationElement.FromHandle(window).FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        }
        catch (Exception ex) when (IsBusy(ex))
        {
            return null;
        }
    }

    /// <summary>Whether a UI Automation call failed because Spotify re-rendered, closed a window, or is busy.</summary>
    public static bool IsBusy(Exception ex) =>
        ex is ElementNotAvailableException or COMException or ArgumentException or InvalidOperationException or TimeoutException;

    private static HashSet<int> ProcessIds() => WithProcesses(processes => processes.Select(p => p.Id).ToHashSet());

    /// <summary>Every top-level window of Spotify's processes, hidden ones included.</summary>
    private static unsafe List<(IntPtr Window, int ProcessId)> TopWindows()
    {
        // EnumWindows, not a FindWindowEx loop: that stops early when the window it continues from closes, and
        // Spotify opens and closes windows (tooltips, menus) all the time.
        var windows = new List<IntPtr>();
        var state = GCHandle.Alloc(windows);
        try
        {
            EnumWindows(&CollectWindow, GCHandle.ToIntPtr(state));
        }
        finally
        {
            state.Free();
        }

        var spotify = ProcessIds();
        var found = new List<(IntPtr, int)>();
        foreach (var window in windows)
        {
            GetWindowThreadProcessId(window, out var processId);
            if (spotify.Contains((int)processId)) found.Add((window, (int)processId));
        }
        return found;
    }

    [UnmanagedCallersOnly]
    private static int CollectWindow(IntPtr window, IntPtr state)
    {
        ((List<IntPtr>)GCHandle.FromIntPtr(state).Target!).Add(window);
        return 1; // go on
    }

    private static void EndProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill();
            AppLog.Warn("Spotify didn't take a link in time and said it wasn't responding; Songify closed that message");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone (answered), or not ours to end.
        }
    }

    private static unsafe string ClassName(IntPtr window)
    {
        var name = stackalloc char[64];
        return new string(name, 0, GetClassNameW(window, name, 64));
    }

    /// <summary>Whether the window's thread handles messages (Windows deems one hung after 5 s without).</summary>
    private static bool Answers(IntPtr window) =>
        SendMessageTimeoutW(window, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0x2 /* SMTO_ABORTIFHUNG */, 5000, out _) != IntPtr.Zero;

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

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(delegate* unmanaged<IntPtr, IntPtr, int> callback, IntPtr state);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetClassNameW(IntPtr window, char* name, int max);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr window);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
}
