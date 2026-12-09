# Karaoke scoring

Ruse can score a singer against the **vocal stem** of a separated song. The
reference melody is generated locally from the `Vocals` stem and cached; the
microphone is analysed in real time and compared to that melody.

## Requirements

- A karaoke or stem file player with a separated **`Vocals`** file next to it
  (for example `...\Stems\Artist - Title\Karaoke.wav` and `Vocals.wav`).
- Routing running, so the karaoke player can actually play.
- A microphone input on the canvas, or at least one Windows input device.
- Karaoke speed **1×**, tape mode **off**, loop **off**. Scoring is pitched
  against the original vocal stem, so these would change the timing or key.

If only the original mix exists, run **Stems** first. Ruse looks for `Vocals` in
the same folder and then in `Documents\Ruse\Stems\<source name>`.

## Using it

1. Load the karaoke file player.
2. Optional: press **Lyrics** so the score panel can show the current line.
   The lyrics panel also has a microphone button that opens the score.
3. Press **Sing** on the file player (or the microphone button on the lyrics
   panel). Drag the panel by its header to move it; double-click the header to
   reset its position. Both panels remember where you left them.
4. Ruse analyses the vocal stem the first time (progress is shown) and then
   caches the reference.
5. Choose the **Microphone** if more than one input is available.
6. Choose **Easy** (±2 semitones), **Medium** (±1) or **Hard** (±0.5).
7. Adjust **Latency** if the score feels late or early. Wired microphones are
   usually around 80–150 ms; Bluetooth headsets need more.
8. Press **Start**. The karaoke player starts if it is stopped; the score
   begins with the first reference note.
9. Press **Stop** or let the karaoke end to see the final result and local best.

## How the score is calculated

- **Pitch (60%)**: each reference note is compared with the microphone pitch
  frame by frame. Octaves are folded by default: the correct pitch class in any
  octave counts, so a deeper voice can sing an octave below and a higher voice
  an octave above. Every frame in a note counts, including missed or silent
  frames, so stopping halfway through a phrase is not free.
- **Rhythm (25%)**: the first voiced frame of each note is compared with the
  reference note start. A note is worth full timing credit within 60 ms, falls
  to half credit at 180 ms and to zero at 300 ms. Notes that are never sung get
  no rhythm credit.
- **Expression (15%)**: rewards controlled dynamic variation. A completely flat
  level scores lower; natural changes in loudness score higher. Very wild level
  changes are moderated. This is a practice measure, not an artistic judgement.
- **Total**: 60% pitch + 25% rhythm + 15% expression.
- **Notes hit** counts notes where at least half of the scored frames matched.
- The best total is stored locally.

The reference analyser skips silence and low-confidence frames, smooths the
pitch contour and groups stable semitones into notes. Notes outside the normal
lead-vocal range are discarded.

The pitch lane folds your live note into the reference octave for drawing, so it
lines up with the notes; the note name beside the score still shows the octave
you actually sang.

## Lazy loading

Nothing in the score path runs at app startup:

- the **Sing** panel is a lazy WebUI chunk;
- the score state store is imported on the first score message;
- the vocal-stem analyser runs only after **Sing**;
- the score CSS is loaded with the panel.

Microphone audio is not recorded or uploaded. The generated reference is cached
in `Documents\Ruse\Scores`; the local best score is stored next to that cache.
Score files are not included in support bundles.

## Limitations

- Scoring needs a vocal stem; it will not invent a melody from a karaoke or
  instrumental mix.
- Backing vocals and harmonies in the vocal stem can produce extra reference
  notes. A cleaner vocal stem gives a better score.
- Speaker bleed can confuse pitch detection. Use headphones or a directional
  microphone.
- Rhythm is measured from note starts, not from every internal subdivision.
  Early entrances before a contiguous note are not separately detected.
- Expression measures level dynamics; it does not judge vibrato, phrasing or
  artistic style.
- The generated reference is a practice aid, not a professional vocal
  assessment.
