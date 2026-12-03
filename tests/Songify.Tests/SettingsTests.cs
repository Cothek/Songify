using Songify.Core.Infrastructure;
using Songify.Core.Models;
using Songify.Core.Processing;

namespace Songify.Tests;

public class SettingsTests
{
    [Fact]
    public void Theme_defaults_to_windows_for_older_settings_files_and_round_trips()
    {
        var dir = Directory.CreateTempSubdirectory("songify-settings-");
        try
        {
            var file = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(file, """{ "Format": "Flac" }"""); // written before the theme setting existed
            var older = JsonFile.Load<AppSettings>(file)!;
            Assert.Equal(AppTheme.System, older.Theme);
            Assert.True(older.LevelOnSave); // upgraders get new songs levelled too
            Assert.Equal(AppSettings.DefaultLevelTarget, older.LevelTargetLufs);

            JsonFile.Save(file, new AppSettings { Theme = AppTheme.Dark });
            Assert.Equal(AppTheme.Dark, JsonFile.Load<AppSettings>(file)!.Theme);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_copy_has_its_own_playlist_names()
    {
        var original = new AppSettings { Playlists = ["p"], PlaylistTitles = { ["p"] = "Chill mix" } };
        var copy = original.Clone();
        copy.PlaylistTitles["p"] = "Renamed";
        Assert.Equal("Chill mix", original.PlaylistTitles["p"]);
    }

    [Fact]
    public void Removing_a_playlist_forgets_its_name()
    {
        var s = new AppSettings { Playlists = ["a", "b"], PlaylistTitles = { ["a"] = "A", ["b"] = "B" } };
        s.SetPlaylists(["b"]);
        Assert.Equal(["b"], s.Playlists);
        Assert.Equal(["b"], s.PlaylistTitles.Keys);
    }

    [Fact]
    public void A_hand_edited_null_playlist_list_loads_as_empty()
    {
        var dir = Directory.CreateTempSubdirectory("songify-settings-");
        try
        {
            var file = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(file, """{ "Playlists": null, "PlaylistTitles": null }""");
            var s = JsonFile.Load<AppSettings>(file)!.Sanitize();
            Assert.Empty(s.Playlists);
            Assert.Empty(s.Clone().PlaylistTitles);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_playlist_name_is_remembered_only_while_the_playlist_is_kept()
    {
        var dir = Directory.CreateTempSubdirectory("songify-titles-");
        try
        {
            var paths = new AppPaths(Path.Combine(dir.FullName, "data"), Path.Combine(dir.FullName, "local"));
            Directory.CreateDirectory(paths.DataDir);
            JsonFile.Save(paths.SettingsFile, new AppSettings { Playlists = ["kept"] });
            var renamed = new List<(string, string)>();
            await using (var service = new SongifyService(paths))
            {
                service.PlaylistTitleChanged += (url, title) => renamed.Add((url, title));
                service.RememberTitle("kept", "Chill mix");
                service.RememberTitle("kept", "Chill mix"); // unchanged: no second event
                service.RememberTitle("removed", "Old list"); // removed while it was being checked
            }

            Assert.Equal([("kept", "Chill mix")], renamed);
            var saved = JsonFile.Load<AppSettings>(paths.SettingsFile)!;
            Assert.Equal("Chill mix", saved.PlaylistTitles["kept"]);
            Assert.False(saved.PlaylistTitles.ContainsKey("removed"));
        }
        finally
        {
            // The service points the shared log at this folder; another test may still be writing to it.
            AppLog.FilePath = null;
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(AudioFormat.Original, "Original")]
    [InlineData(AudioFormat.Aac, "AAC")]
    [InlineData(AudioFormat.Flac, "FLAC")]
    [InlineData(AudioFormat.Mp3, "MP3")]
    public void A_format_has_a_short_name_for_summaries(AudioFormat format, string name) =>
        Assert.Equal(name, format.ShortName());

    [Fact]
    public void Sanitize_resets_enum_values_a_hand_edited_file_made_invalid()
    {
        var s = new AppSettings { Format = (AudioFormat)99, Theme = (AppTheme)7, BitrateKbps = 192 }.Sanitize();

        Assert.Equal(new AppSettings().Format, s.Format);
        Assert.Equal(AppTheme.System, s.Theme);
        Assert.Equal(192, s.BitrateKbps);
    }
}
