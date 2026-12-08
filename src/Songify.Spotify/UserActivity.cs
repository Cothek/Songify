using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Songify.Spotify;

/// <summary>Whether someone is using the PC: recent keyboard/mouse input, or another app playing sound.</summary>
internal static partial class UserActivity
{
    /// <summary>Quieter than this (0..1 peak) counts as not playing: open but idle streams report ~0.</summary>
    private const float AudiblePeak = 0.001f;

    /// <summary>Tick count (ms since boot, wraps) of the last keyboard or mouse input.</summary>
    public static uint LastInputTick()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Time : unchecked((uint)Environment.TickCount);
    }

    public static TimeSpan InputIdle => TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - LastInputTick()));

    /// <summary>
    /// Why the PC seems in use (null: the user is away): input within <paramref name="idle"/>, or an app playing
    /// something audible (a film or call with no input isn't "away"). Includes Spotify itself: the user may be
    /// listening from across the room. Phrased to follow "because": "this PC was used 2 min ago".
    /// </summary>
    public static string? InUse(TimeSpan idle)
    {
        var input = InputIdle;
        if (input < idle)
            return input < TimeSpan.FromMinutes(1) ? "this PC was used less than a minute ago" : $"this PC was used {(int)input.TotalMinutes} min ago";
        return AppPlaying() is { } app ? $"{app} is playing sound" : null;
    }

    /// <summary>The name of an app playing something audible, if any.</summary>
    private static string? AppPlaying()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var sessions = device.AudioSessionManager.Sessions;
        var self = (uint)Environment.ProcessId;
        for (var i = 0; i < sessions.Count; i++)
        {
            using var session = sessions[i];
            if (session.IsSystemSoundsSession || session.GetProcessID == self) continue;
            if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive
                && session.AudioMeterInformation.MasterPeakValue > AudiblePeak)
                return AppName(session.GetProcessID);
        }
        return null;
    }

    /// <summary>"Google Chrome", from the program's description; its file name, or "Another app", if that can't be read.</summary>
    private static string AppName(uint processId)
    {
        // Only for the note: never let it fail the recording.
        try
        {
            using var process = Process.GetProcessById((int)processId);
            try
            {
                if (process.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } description) return description.Trim();
            }
            catch (Exception) { } // another user's or elevated, or its file was replaced by an update
            return process.ProcessName;
        }
        catch (Exception)
        {
            return "Another app"; // already closed
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetLastInputInfo(ref LastInputInfo info);
}
