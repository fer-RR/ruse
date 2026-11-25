# Ruse 0.9.24

This release brings instruments and MIDI to the timeline. Play a VST3 instrument
from a timeline track, record an audio take, record and edit MIDI clips in a
piano roll, shape them with CC and pitch bend, and print them to audio. Every
recording can start after a metronome count-in.

## Speech and dubbing

- A new `Speech latency` setting adds a `Dubbing (faster)` profile. It shortens
  the VAD hangover and maximum segment and gives speech models a tighter thread
  budget so ASR, translation and TTS do not compete for every core.
- The isolated Supertonic host now stays loaded between clauses and speak
  commands, so repeated dubbing does not pay a model load each time. Selecting
  the model warms it in the background.
- Qwen translation uses the previous source and translation as context, which
  keeps pronouns, names and tone consistent across consecutive lines.
- `ruse.log` records ASR, translation and TTS timing, including first-clause
  latency, for diagnosing slow routes.

## Effects

- Added **Plate reverb**, a diffused and modulated feedback-delay-network tank
  with predelay, size, decay, damping, diffusion, modulation, width and mix.
- The **Compressor** now has soft knee, peak/RMS detection, a sidechain
  high-pass, optional lookahead and the same parameter names as before, so old
  presets still load.
- Added **RNNoise**, a neural voice-noise suppressor with a dry/wet mix and
  10 ms frame latency.
- Added **Pitch shift (Stretch)** using Signalsmith Stretch, with pitch, formant
  and mix controls. The original phase-vocoder pitch shifter remains for
  lower-latency use.
- Timeline clip stretching now uses Signalsmith Stretch directly, with the
  phase-vocoder resample path as a fallback.
- Added optional **DeepFilterNet3** full-band speech cleanup. The runtime and
  model are downloaded separately, pinned by SHA-256; no audio leaves the PC.
- Existing Freeverb and room reverb types remain available for compatibility.

## Instruments on the timeline

- Drop a VST3 instrument on the timeline as a generator track. Clips on the
  track gate the instrument and route it into the graph.
- `Record take` records the instrument's processed output, compensates the
  latency the plugin reports, adds a `<name> take` audio track and bypasses the
  live instrument.
- Instrument tracks and their automation are restored when a preset is reloaded.

## MIDI clips and piano roll

- `Record MIDI` captures what you play on the selected controller into a MIDI
  clip on the instrument track.
- The piano roll lets you draw, move and resize notes, snap and quantize them,
  multi-select, duplicate and delete, edit each note's velocity and audition
  notes while editing.
- Undo/redo and an unsaved-changes guard cover both notes and controller edits.
- MIDI clips persist, split, trim, duplicate, copy and paste, and follow the
  timeline loop.

## Controllers and pitch bend

- Recording captures every CC and 14-bit pitch bend along with the notes, with
  value thinning to keep dense gestures manageable.
- Edit Pitch bend, Mod (CC1), Volume (CC7), Expression (CC11) and Sustain (CC64)
  in a controller lane under the piano roll.
- Hardware pitch bend now reaches VST3 instruments correctly instead of being
  sent as a CC, and the panic message resets pitch bend.

## Count-in

- Turn on `Before record` to start each recording after the metronome count-in.
  It applies to audio takes, MIDI takes and the timeline mix recorder.
- The count-in length follows the timeline meter and can be cancelled from Stop,
  Pause or Clear.
- Instrument and MIDI takes re-check that the input is still available after the
  count-in before recording begins.

## Baking and scheduling

- `Bake MIDI to audio` renders a MIDI clip offline through an isolated VST3 host,
  with plugin latency compensation, so MIDI parts can be mixed as audio.
- MIDI playback is scheduled per block from a cached event list, with loop-aware
  chunking and a panic at each loop wrap.

## Fixes

- Reloading a preset no longer leaves instrument tracks or automation pointing at
  deleted nodes.
- Offline rendering only uses trusted VST3 bundles and caps note and event counts.
- The MIDI binding list now distinguishes notes, CC and pitch bend.

## Validation

- 0-warning build, regression 19/19, Web UI 70/70.
