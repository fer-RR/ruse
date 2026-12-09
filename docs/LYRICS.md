# Lyrics

The file player can show time-synced lyrics while a file, sample or karaoke stem
is playing. Lookup is always started by the user; Ruse does not fetch lyrics in
the background.

## Finding lyrics

1. Add a file player, or run **Separate stems** and use the **Karaoke** player.
2. Press **Lyrics** in the file player controls.
3. Ruse first checks lyrics that are already on this computer: a sidecar file
   next to the audio, an embedded lyric tag, or a previous lookup in the local
   cache. Only when none exist does it read the track metadata (title, artist
   and album when available) and the exact duration and ask
   [LRCLIB](https://lrclib.net) for a match.
4. If a synced LRC exists, the lyrics panel opens and follows the player
   position. If only plain lyrics exist, they are shown without fake timing.
5. Use the offset buttons to nudge the timing if a particular copy of the track
   starts slightly differently.
6. Drag the panel by its header to move it, or focus the grip button and use the
   arrow keys. Double-click the header to return it to the default corner.

The button also works on ordinary file players, not only karaoke stems. The
panel, its styles and the LRCLIB/YAML helpers are loaded on demand: the normal
app startup does not create the lyrics HTTP client or initialise the YAML
parser.

When LRCLIB has a word-synced **Lyricsfile** or the imported `.lrc` is enhanced
LRC (`[00:12.00]<00:12.00>word <00:12.30>word`), the current line highlights one
word at a time. Records without word timing keep line-level highlighting.

## Local lyrics

Ruse looks for these files before going online:

- `Song.lrc`, `Song.txt`, `Song.lyrics`, `Song.lyricsfile.yaml` next to the
  audio file.
- The same names inside a `Lyrics` subfolder next to the audio file.
- `Artist - Title.lrc` or `Title.lrc` inside the audio folder, the `Lyrics`
  subfolder, or `Documents\Ruse\Lyrics`.
- Embedded lyrics in the source file's tags.

For stems, Ruse reads the `metadata.json` written by stem separation and also
checks the original source folder. A `.lrc` downloaded next to the original song
therefore works for `Vocals`, `Karaoke` and the other stems without copying it.
Press **Refresh** to skip local files and force an online lookup.

## Import and cache

- **Import lyrics** accepts an existing `.lrc` or `.txt` file.
- Matches are cached under `Documents\Ruse\Lyrics` so a second press works
  offline. Cache entries are tied to the file path, size and modification time.
- **Remove** deletes the cached lyrics for that file. A local `.lrc`/`.txt` you
  saved yourself is left untouched, so it will be picked up again next time.
- The cache is per user and is never uploaded or included in support bundles.

## Match quality

The lookup uses the file tags when present. For stem files such as
`Karaoke.wav`, Ruse uses the parent folder name (`Artist - Title`) because the
stem itself usually has no tags. If the filename/folder is not enough, the
fallback search uses the title and artist text.

LRCLIB matches duration within about two seconds. A different edit, live version
or remaster can therefore return the wrong timing; use the offset or import a
correct `.lrc`.

## Licence and privacy

Lyrics are copyrighted. Ruse only fetches them when the user asks, displays them
locally and caches them for that user. The default provider is LRCLIB, a free
community database. Do not redistribute fetched lyrics.

Ruse identifies itself in HTTP requests and honours LRCLIB's rate limits and
`Retry-After` responses. No API key is required.

## Limitations

- Word-level timing is shown when LRCLIB returns a word-synced **Lyricsfile**
  (`hasWordSync`) or the imported LRC contains enhanced word tags. Not every
  track has this data, so many tracks remain line-synced.
- Plain lyrics have no timing.
- Automatic alignment of plain lyrics with the vocals stem (Whisper) is a
  future experimental step.
