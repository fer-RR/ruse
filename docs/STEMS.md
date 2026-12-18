# Neural stem separation

The file player can split a loaded file into separate stems with Demucs. It is
an offline job: the graph keeps playing normally while the separator runs, and
the stems are added as file players when it finishes.

## How it works

1. Click **Stems** on a file player, then **Download** a model (or **Separate
   stems** if one is already installed). The gear button opens **Settings →
   Stems**. Asking for stems on several players queues them in the order they
   were requested; one separation runs at a time.
2. Ruse decodes the source, resamples it to 44.1 kHz stereo, writes a temporary
   WAV and runs the bundled `demucs_mt.exe`.
3. The `target_*_*.wav` files are converted and moved to
   `Documents\Ruse\Stems\<file name>\` (or the folder chosen in Settings) and
   imported as file players inside a `Stems: <file name>` frame.
4. The non-karaoke stems are connected to the outputs the original player was
   already routed to. If it had no route, the first physical output is used. The
   original player is muted so the stems do not double its signal. A karaoke
   stem is never connected automatically. Stem players are always added stopped,
   even when **Autoplay file players** is on; use the frame's Play button when
   you are ready so the group starts aligned.
5. Cancel removes a queued job or stops the active one; other queued jobs keep
   running. The model stays installed for next time.

The model and the native host are lazy: nothing is loaded or spawned until the
user asks for separation.

## Models

| Id | Stems | Size | SHA-256 |
| --- | --- | --- | --- |
| `htdemucs` (default) | vocals, drums, bass, other | 83,994,361 B | `72B17C42D308982DDB5069BC3BF48B81A5AAC4CB6516E4366C0FA7CEF6DF0064` |
| `htdemucs_6s` | the four above plus guitar and piano | 54,855,129 B | `09704F4CEAE204E56E77D5EEFD6AC71D7275BE81FD507E6913371D59ABCEE856` |

Both models are downloaded from
<https://huggingface.co/datasets/Retrobear/demucs.cpp>. The 6-source model is
experimental, especially the piano stem. Models are selected in **Settings →
Stems** and can be deleted there.

## Karaoke

**Also create karaoke** (in the stem panel or **Settings → Stems**) writes one
extra file. It is built as the original mix minus the vocal stem, which keeps the
instruments in their original phase instead of relying on the six experimental
stems to sum perfectly. If the separator did not keep the input, it falls back to
summing all non-vocal stems. The vocal polarity is chosen automatically, and a
hot result is turned down just enough to leave headroom instead of clipping.

No additional model is needed. For the 6-source model the karaoke therefore
contains everything except the separated vocals (drums, bass, other, guitar and
piano).

## Export

- Sample rate: **48 kHz** by default, or 44.1 kHz. Demucs itself works at
  44.1 kHz. Exporting at the active graph/output rate avoids resampling when
  the file is played (the graph can run at 44.1, 48 or 96 kHz).
- Format: **32-bit float WAV** or **24-bit FLAC** (lossless, usually smaller).
- The output folder defaults to `Documents\Ruse\Stems` and can be changed in
  **Settings → Stems**. The same tab has **Open stems folder**.
- Each separation gets its own subfolder named after the source file; a suffix
  is added if the folder already has files.

## Metadata

Every stem folder gets a `metadata.json` sidecar with the source track's title,
artist, album, album artist, year, genre, track/disc numbers, comment, ISRC,
MusicBrainz identifiers, AcoustID, barcode, catalogue number, duration, source
path, source size, modification time and the separation model used. This lets
the lyrics lookup and other tools recognise the stems even after they are moved
or the source file is renamed.

The same basic tags are also written into the stem files themselves:

- WAV files receive RIFF INFO title, artist, album, year, track, genre, comment
  and software fields.
- FLAC files receive the full set, including the extended MusicBrainz and
  AcoustID fields.
- The comment field keeps the original comment (when present) and appends
  `Ruse stem: <name> (<model>)`.

Tag writes are best-effort: if a codec rejects the metadata, the audio and
`metadata.json` are still written.

## Layout

Stems are placed in a frame next to the original player. Two columns are used
for up to four output players, three columns for five or more (karaoke counts as
one). The frame is sized for the widest file player node (340 px) and for the
height of a node with its stem panel open, so every stem stays inside the frame.
A second separation of the same player is placed clear of the first one instead
of stacking on top of it.

## Licence

- The Demucs code is MIT. The pretrained weights are **not** MIT: the author
  states they are provided for scientific purposes only
  (<https://github.com/facebookresearch/demucs/issues/327>). Ruse therefore does
  not bundle or redistribute the weights; the user downloads them on demand.
- The bundled native host is MIT (`demucs.cpp`), statically links libnyquist
  (BSD-2-Clause) and its permissive codec decoders, and uses Eigen 3.4.90
  (MPL-2.0). See `THIRD-PARTY-NOTICES.md` and `LICENSES/`.

## Rebuilding the native host

`src/Ruse.App/Assets/StemHost/demucs_mt.exe` is built from a pinned
`demucs.cpp` commit. To rebuild it:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-demucs.ps1
```

Requirements: Git and Visual Studio Build Tools with the MSVC C++ workload and
CMake. The script clones the source into `third_party/` (ignored by Git), applies
`scripts/demucs-cpp-msvc.patch`, builds a self-contained x64 executable with the
static CRT and AVX2, and copies it into `Assets/StemHost/`.

The patch only adjusts the Windows build: the upstream project targets
gcc/clang flags, OpenBLAS and OpenMP. The shipped binary uses Eigen's built-in
kernels, so it has no redistributable DLL dependencies.

## Performance

Separation runs on the CPU and is not real-time. The host uses at most four
worker threads, and fewer for short files: the upstream driver reads 1.5 s of
overlap around each segment and is unsafe when a segment is shorter than that.
A four-minute track takes several minutes on a modern desktop CPU; the UI
reports progress and can cancel at any point.
