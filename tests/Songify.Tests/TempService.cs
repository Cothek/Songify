using Songify.Core.Infrastructure;
using Songify.Core.Processing;

namespace Songify.Tests;

/// <summary>A <see cref="SongifyService"/> on a throwaway data folder, deleted afterwards.</summary>
internal static class TempService
{
    /// <summary>
    /// Makes the data folder, lets <paramref name="seed"/> write files into it (settings, library) before the service
    /// starts, then runs <paramref name="test"/>. The service is disposed (saving its library) before the folder goes,
    /// so a test may also read the files back after <paramref name="test"/>, in <paramref name="after"/>.
    /// </summary>
    public static async Task RunAsync(
        string name, Action<AppPaths> seed, Func<SongifyService, Task> test, Action<AppPaths>? after = null)
    {
        var dir = Directory.CreateTempSubdirectory($"songify-{name}-");
        try
        {
            var paths = new AppPaths(Path.Combine(dir.FullName, "data"), Path.Combine(dir.FullName, "local"));
            Directory.CreateDirectory(paths.DataDir);
            seed(paths);
            await using (var service = new SongifyService(paths))
                await test(service);
            after?.Invoke(paths);
        }
        finally
        {
            // The service points the shared log at this folder; another test may still be writing to it.
            AppLog.FilePath = null;
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
