# Songify

Windows app that watches YouTube playlists and saves each song as an audio file in the format, bitrate and folder you choose.

For each video in a playlist it:

1. With Spotify recording on (the default for new installs), finds the song on Spotify and records it from the Spotify desktop app (see [Spotify recording](#spotify-recording)).
2. If Spotify doesn't have the song or can't record it, searches YouTube Music for the official album track (no music-video intros/outros) and checks it against the video's title, artist and length.
3. Otherwise saves the video's own audio and flags it "Saved – check".
4. Converts to MP3, AAC, Opus, Ogg Vorbis, FLAC or WAV with ffmpeg, or with **Original** keeps YouTube's audio stream untouched (usually Opus, about 130–160 kbps, saved as `.opus`). Writes title/artist/album tags and cover art to every format except WAV (and the rare Original that isn't Opus, AAC, Vorbis or MP3, saved as `.mka`); the song list's Quality column shows each file's codec and bitrate.

Songify remembers every video it has processed, so a song is never downloaded twice and a restart resumes unfinished work.

## Playlists and settings

The left side lists your playlists by name, each with its number of songs and what's happening to them (for example "42 songs · 2 to check"). Click a playlist to show only its songs, or **All songs** for every song. **Add playlist** takes a YouTube playlist link; remove one with the × on its row, the Delete key or right-click → **Remove playlist**. Its songs leave the list too, and the ones waiting to be saved aren't saved (one being downloaded or recorded at that moment finishes); saved files stay in the folder. Songify still remembers those songs, so adding the playlist again brings them back without saving them twice. A playlist shows its link until Songify has checked it once and learned its name. A song that's on more than one playlist is saved once and shows under the playlist that found it first (or, once that one is removed, under another playlist that has it).

New songs are saved in the **recording folder** (`Music\Songify recordings` unless you change it in Settings) and show as "Saved". Once you've listened to them, select them (the **Not in library** tab lists them all) and click **Move to library** (the folder-arrow button above the list, or right-click). Songify moves them to your **music folder**, where they show as "In library". A file of the same name already there gets " (2)". Moving doesn't clear "check": that's still **Mark as checked**. A redone song goes back to the recording folder. Songs saved before the recording folder existed count as being in the library.

To take single songs off the list, select them and press Delete, or right-click → **Remove from list…**. Their files stay in the folder, and Songify doesn't save them again, even while they're on the playlist. This can't be undone, also not by adding the playlist again. A song that's being downloaded or recorded at that moment can't be removed until it's done.

Below the playlists, a summary shows where songs are saved, in which format, at which loudness and from which sources. **Settings** (the gear at the summary's top right) changes those, along with the file name pattern, the theme and update checks. Changes are saved as you make them.

## Checking and editing songs

Songs saved from the video's audio or from a lower-confidence match are listed under **To check**. Double-click a saved song (or select it and press F2, or right-click → **Edit song…**) to fix its title, artist, album, album artist and year. Saving rewrites the file's tags without re-encoding the audio, keeps the cover art, renames the file from the **File name** pattern, and marks the song as checked. Close the song in your music player first: Songify can't change a file that's open, and leaves it untouched if it is. To clear the flag without editing, right-click → **Mark as checked** (works on several selected songs).

Editing fixes names, not the recording: if the saved audio is the wrong version, editing won't change that.

To save songs again, select them (Ctrl- or Shift-click for several) and right-click → **Redo…**: their files go to the Recycle Bin and the songs are saved again from the start, as if new. Redo fixes a bad recording (an ad, a cut-off ending), but Spotify will usually find the same track again. If that track is the wrong one, use **Redo from YouTube Music…** (there while Spotify recording is on), which skips Spotify for those songs (falling back to the video's audio as usual); a later **Redo** goes back to Spotify. Close the songs in your music player first: a file that's open stays, and its song isn't redone. If the **Level volume** window has scanned a song that's redone since, levelling or replacing it says to scan again.

## Levelling the volume

New songs are levelled as they're saved (**Level the volume** in **Settings**, on by default). Songify measures the downloaded or recorded audio and applies the change while converting it, so there's no second conversion. With the **Original** format, Opus audio is levelled through its header without converting it; AAC audio (.m4a, which YouTube sends now and then) is saved at its own volume. A song that can't be measured is saved at its own volume and noted in the log. It costs a second or two per song. Songs saved earlier aren't changed: level them with **Level volume** (the speaker button). Both use the same target.

**Level volume** (the speaker button above the song list) makes the songs in any folder play equally loud, in any player. It measures each song's loudness (EBU R128, with ffmpeg) and turns it up or down to the target you pick: −14 LUFS (like Spotify and YouTube), −16 or −18. A quiet song is turned up only until its peaks reach −1 dBTP, so it never clips; it may then stay a little quieter than the rest.

The volume itself changes, not a ReplayGain tag, so it works in players that ignore those tags (Windows Media Player, many phones and cars):

- **MP3:** without re-encoding, by changing each frame's gain (as mp3gain does), in steps of 1.5 dB.
- **Opus:** without re-encoding, through the output gain in the file's header.
- **FLAC, WAV:** the samples are scaled and saved again in the same lossless format (no codec loss).
- **AAC (.m4a), Ogg Vorbis:** decoded and encoded again at the same bitrate, which loses a little quality. The Quality column says "Re-encoded".

Tags and cover art are kept (WAV files keep their tags but lose an embedded cover). ReplayGain, R128, mp3gain and iTunes Sound Check tags are removed, since they'd now be wrong.

By default the levelled songs are saved as copies in a separate folder (`<folder> (levelled)`, with the same subfolders), so you can listen to them first. When they sound right, select them and click **Replace originals…**: each copy takes its original's place, and the original goes to the Recycle Bin. You can also level the songs in place; the originals then go to the Recycle Bin right away. On a drive without a Recycle Bin (a network drive), Windows asks before deleting them for good.

## Spotify recording

Songify records each song from the Spotify desktop app first (a Free account works), so you get Spotify's album version. Without the Spotify API it finds the song with the Spotify app's own search, picking the result whose title, artist and length match the video (Spotify's public track page gives the length). Songs Spotify doesn't have come from YouTube Music instead, as do all songs if the Spotify app isn't installed (the setting then says so). Spotify Free streams at 160 kbps, about the same as YouTube Music's album audio, and the recording is encoded once more, so it isn't higher quality than a YouTube Music album track.

Spotify recording is on by default for new installs only. If you used an earlier version, turn on **The Spotify app** in **Settings** under **Where songs come from**. Turning it on asks you to confirm, with the points below.

How a recording works: Songify searches for the song in Spotify (which brings Spotify's window to the front, so this waits like the recording does), opens the song, records only Spotify's audio (Windows per-app capture), and uses what Spotify reports as playing to cut out ads and anything played after the song. Recordings run in real time, one at a time, so a long playlist takes hours; songs show "Waiting to record" meanwhile, including ones Spotify turns out not to have. The song's note says what it waits for: its turn, the PC to be idle (and why it isn't: when it was last used, or which app is playing sound), or an update to restart Songify. While recording, Songify mutes your PC's sound output (the recording isn't affected); if Songify crashes mid-recording, it unmutes on its next start. After each song it pauses Spotify, often on the ad that follows; Spotify Free ignores searches while paused on an ad, so if Spotify is still paused there at the next search, Songify plays it (muted) during the search and pauses it again. With **Only while I'm away** (on by default), it waits until nobody has used the keyboard or mouse for the chosen time and no other app is playing sound, and drops and later retries a recording if you touch the PC.

- The **pause** button above the song list stops recording from Spotify until you click it again (it turns into a play button, **Resume recording**), also across restarts: a song being recorded stops and is recorded again from its start later, and new songs wait too (they're looked up in Spotify first). Only songs already headed to YouTube still download.
- Keep Spotify's own volume at 100% and don't mute Spotify in the Windows volume mixer: the recording follows them.
- One Spotify account plays on one device at a time. If Spotify on this PC shows "Playing on" another device, Songify moves playback to **This computer** (paused) before each song, which stops it on the other device. So don't listen to the same account elsewhere while Songify records, and note that **Only while I'm away** only watches this PC. This needs Spotify in English; if Spotify can't be moved, Songify pauses recording for 15 minutes, as for a Spotify that doesn't respond. A song that's still silent 10 s in is taken from YouTube.
- Turn off Crossfade and Automix in Spotify's Playback settings if your account has them: they blend the song into the next one.
- With **Original** format, recordings are saved as Ogg Vorbis 160 kbps, Spotify Free's own quality.
- If Spotify plays something else (Free accounts have an unpublished daily limit on choosing songs), Songify pauses recording for an hour, then records the next songs and tries that one again, up to three times before taking it from YouTube. If Spotify doesn't respond (it hung, didn't take Songify's link, or its search kept showing the previous results), Songify pauses recording for 15 minutes, with the same three tries; after three tries in a row, the next songs go to YouTube until Spotify responds again. Songify doesn't open songs in a hung Spotify, and closes the "Spotify application is not responding" message a lost link leaves (as answering No would; Spotify keeps running). Any other recording failure takes the song from YouTube right away.
- If the whole internet connection is down, songs aren't failed: Songify pauses, the songs it was working on show "Waiting for the internet connection to come back", and it carries on by itself once it's back. A recording that stops because the connection dropped is recorded again then, rather than taken from YouTube.
- Recording breaks Spotify's Terms of Use and could get the account banned. Use a separate free account.

## Download

1. Open the [latest release](https://github.com/Cothek/Songify/releases/latest) and download **Songify-win-x64.zip** (Windows 10 version 2004 or later, or Windows 11; 64-bit).
2. Unzip it anywhere and run **Songify.exe**. Nothing else needs to be installed.
3. Windows may say "Windows protected your PC", because the app isn't code-signed. Click **More info → Run anyway**.

### Updates

Songify checks GitHub for a new release twice a day (turn it off in **Settings**, where **Check now** asks right away). When one is out, a bar offers **Update and restart**: Songify downloads the new `Songify.exe`, lets the songs it's saving finish (new ones wait) and closes; the new version then puts itself in place of the old `Songify.exe` and starts. Your settings, library and queue are kept. Nothing installs without your click. Pre-releases aren't offered, and builds made from source (version `0.0.0-dev`) never update.

The update replaces `Songify.exe` in the folder it runs from, so that folder must be writable (not `Program Files` without admin rights, and not a temporary folder: unzip Songify before running it). Like the first download, updates aren't code-signed: Songify only accepts a download from this repository's GitHub releases, over HTTPS, matching the checksum GitHub lists for it.

If the new version closes or hangs before showing its window (Songify waits up to two minutes), Songify puts the previous version back, restarts it, and doesn't offer that version again; the next one is offered as usual. If a new version breaks later, after it has started, download the previous one from [Releases](https://github.com/Cothek/Songify/releases).

While an update runs you may see `Songify.exe.old`, `.new` or `.failed` next to `Songify.exe`; they're deleted when Songify next starts. `Songify.update-failed.json` remembers a version that didn't start and goes away once you're on that version or a newer one.

`Songify.exe` is a single file that unpacks part of itself (about 8 MB) to `%TEMP%\.net\Songify` on first start, in a new folder for each version. Songify deletes the folders of earlier versions when it starts.

## Build from source

Requires the .NET 10 SDK (use the `dotnet` command line or Visual Studio 2026; Visual Studio 2022 can't open .NET 10 projects).

```powershell
dotnet run --project src/Songify.App
```

To build the same single-file `Songify.exe` as the download (into `artifacts\publish\win-x64`):

```powershell
dotnet publish src/Songify.App -p:PublishProfile=win-x64
```

## First start

On first start Songify downloads its tools (about 150 MB) into `%LOCALAPPDATA%\Songify\tools`: [yt-dlp](https://github.com/yt-dlp/yt-dlp), [ffmpeg](https://www.gyan.dev/ffmpeg/builds/) and [Deno](https://deno.com) (yt-dlp needs a JavaScript runtime for YouTube). yt-dlp updates itself once a day.

Settings and the track library live in `%APPDATA%\Songify` (`settings.json`, `library.json`, `songify.log`); **Settings** → **Open log folder** opens it. Set `SONGIFY_DATA_DIR` to use a different folder, e.g. for testing.

## Tests

```powershell
dotnet test
```

Tests that run the real tools (the end-to-end test against YouTube, and the ffmpeg encoding and song-editing tests) are skipped unless `SONGIFY_INTEGRATION=1`; the ffmpeg tests need the tools already downloaded by a first start.

## Releasing

GitHub Actions (`.github/workflows/build.yml`) builds and tests every push to `main` and every pull request. To publish a download, push a version tag; the workflow attaches `Songify-win-x64.zip` to a GitHub release (re-running it replaces the zip):

```powershell
git tag v0.1.0
git push origin v0.1.0
```

A tag with a suffix, like `v0.2.0-beta.1`, is published as a pre-release, so the download link above keeps pointing at the latest stable version.

## Layout

- `src/Songify.Core` – everything but the UI: playlist polling and work queue (`Processing/`), title parsing and match scoring (`Matching/`), yt-dlp and YouTube Music clients (`YouTube/`), ffmpeg encoding, tag editing, file naming and volume levelling (`Audio/`), tool downloads (`Tools/`), self-update from GitHub releases (`Updates/`).
- `src/Songify.Core/Spotify` – choosing the song from Spotify's search results (`SpotifyTrackResolver`), the recorder interface, and finding the song in a capture (`RecordingCutter`).
- `src/Songify.Spotify` – the Windows-only recorder: searching the Spotify app (UI Automation reads its results), per-app audio capture (NAudio), the Windows media session (what Spotify reports as playing), output mute and idle detection. Needs Windows 10 version 2004 or later.
- `src/Songify.App` – WPF window (MVVM via CommunityToolkit.Mvvm). The look comes from [WPF UI](https://github.com/lepoco/wpfui) (Windows 11 Fluent): use its theme brushes (`TextFillColorPrimaryBrush`, `SystemFillColorCriticalBrush`, …) via `DynamicResource` so colors follow the light/dark setting (Settings → Theme; "Match Windows" by default). App-specific styles are in `App.xaml`.
- `tests/Songify.Tests` – xUnit tests.

## Notes

- Downloading from YouTube is against YouTube's Terms of Service. Keep the files for personal use.
- Planned: optionally removing saved songs from the YouTube playlist (needs YouTube Data API sign-in).
