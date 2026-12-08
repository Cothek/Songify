using System.Windows.Automation;
using Songify.Core.Infrastructure;
using Songify.Core.Spotify;

namespace Songify.Spotify;

/// <summary>
/// Spotify Connect: an account plays on one device at a time, and Spotify on this PC can be playing on another one (its
/// player bar then says "Playing on BOHEMOTH"). A song opened here then plays there, and nothing reaches this PC's
/// capture. This moves playback back here through Spotify's device menu ("This computer"). It reads Spotify's English
/// labels; with another language, the recorder's silence check catches a song played elsewhere.
/// </summary>
internal static class SpotifyDevice
{
    private const string PlayingOnPrefix = "Playing on ";
    private const string DevicesButton = "Connect to a device";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);
    private static readonly PropertyCondition IsButton = new(AutomationElement.ControlTypeProperty, ControlType.Button);
    private static Task<string?>? _moving;
    private static bool _toldUnreadable;

    /// <summary>
    /// The device playback was moved from; null when Spotify already plays here, or its window can't be read. Throws
    /// <see cref="SpotifyFailure.PlaysElsewhere"/> when Spotify plays elsewhere and couldn't be moved.
    /// </summary>
    public static async Task<string?> PlayHereAsync(CancellationToken ct)
    {
        // Spotify answers UI Automation on its UI thread: a move still running (Spotify is slow) is waited for, never
        // joined by another, so a busy Spotify isn't swamped until it hangs.
        // One that finished after its waiter gave up: its outcome is old (a failure is observed, so it isn't logged as unhandled).
        if (_moving is { IsCompleted: true } done) { _ = done.Exception; _moving = null; }
        var moving = _moving ??= Task.Run(PlayHere, CancellationToken.None);
        try
        {
            // UI Automation calls can't be stopped: a busy Spotify must not hold up the recorder or closing Songify.
            return await moving.WaitAsync(Timeout, ct);
        }
        catch (TimeoutException)
        {
            AppLog.Warn("Spotify took too long to show which device it plays on");
            return null;
        }
        finally
        {
            if (moving.IsCompleted) _moving = null;
        }
    }

    private static string? PlayHere()
    {
        try
        {
            var handle = SpotifyApp.Windows().FirstOrDefault(h => SpotifyApp.Page(h) is not null);
            if (handle == IntPtr.Zero) return null;
            var window = AutomationElement.FromHandle(handle);
            var (elsewhere, devices) = DeviceButtons(window);
            if (elsewhere is null)
            {
                if (devices is null && !_toldUnreadable)
                {
                    _toldUnreadable = true; // a Spotify in another language, or one that renamed its buttons
                    AppLog.Info($"Songify can't tell which device Spotify plays on: its \"{DevicesButton}\" button wasn't found");
                }
                return null;
            }

            var device = elsewhere.Cached.Name[PlayingOnPrefix.Length..];
            Invoke(elsewhere); // opens the device menu
            var thisComputer = WaitFor(() => Button(window, "This computer")) ?? throw Stuck(device);
            var close = CloseNear(thisComputer);
            Invoke(thisComputer);
            if (WaitFor(() => DeviceButtons(window).PlayingOn is null ? window : null) is null) throw Stuck(device);
            if (close is not null)
            {
                try { Invoke(close); } // the menu, if it stayed open
                catch (Exception ex) when (SpotifyApp.IsBusy(ex)) { }
            }

            AppLog.Info($"Spotify was playing on {device}; Songify moved it to this computer to record");
            return device;
        }
        catch (Exception ex) when (SpotifyApp.IsBusy(ex))
        {
            return null; // Spotify re-rendered while being read: the silence check still catches a song played elsewhere
        }
    }

    private static SpotifyRecordingException Stuck(string device) => new(SpotifyFailure.PlaysElsewhere,
        $"Spotify plays on {device}, not on this PC. In Spotify, choose This computer under Connect to a device.");

    /// <summary>
    /// The player bar's "Playing on …" button (null while Spotify plays here) and its "Connect to a device" button. All
    /// buttons come back with their names in one call: asking each for its name kept Spotify's UI thread busy.
    /// </summary>
    private static (AutomationElement? PlayingOn, AutomationElement? Devices) DeviceButtons(AutomationElement window)
    {
        var cache = new CacheRequest();
        cache.Add(AutomationElement.NameProperty);
        AutomationElementCollection buttons;
        using (cache.Activate())
            buttons = window.FindAll(TreeScope.Descendants, IsButton);

        AutomationElement? playingOn = null, devices = null;
        foreach (AutomationElement button in buttons)
        {
            var name = button.Cached.Name;
            if (name.StartsWith(PlayingOnPrefix, StringComparison.Ordinal)) playingOn ??= button;
            else if (name == DevicesButton) devices ??= button;
        }
        return (playingOn, devices);
    }

    private static AutomationElement? Button(AutomationElement within, string name) =>
        within.FindFirst(TreeScope.Descendants, new AndCondition(IsButton, new PropertyCondition(AutomationElement.NameProperty, name)));

    /// <summary>The device menu's own Close button, looked for only around <paramref name="item"/>.</summary>
    private static AutomationElement? CloseNear(AutomationElement item)
    {
        var parent = TreeWalker.ControlViewWalker.GetParent(item);
        for (var level = 0; parent is not null && level < 4; level++, parent = TreeWalker.ControlViewWalker.GetParent(parent))
            if (Button(parent, "Close") is { } close) return close;
        return null;
    }

    private static void Invoke(AutomationElement element) =>
        ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    /// <summary>Asks for up to 5 s, as Spotify opens its menu or moves playback.</summary>
    private static AutomationElement? WaitFor(Func<AutomationElement?> find)
    {
        for (var i = 0; i < 10; i++)
        {
            try
            {
                if (find() is { } found) return found;
            }
            catch (Exception ex) when (SpotifyApp.IsBusy(ex)) { } // re-rendering after the click: ask again
            Thread.Sleep(Poll);
        }
        return null;
    }
}
