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
3. Press **Sing** on the file player.
4. Ruse analyses the vocal stem the first time (progress is shown) and then
   caches the reference.
5. Choose **Easy** (±2 semitones), **Medium** (±1) or **Hard** (±0.5).
6. Adjust **Latency** if the score feels late or early. Wired microphones are
   usually around 80–150 ms; Bluetooth headsets need more.
7. Press **Start**. The karaoke player starts if it is stopped; the score
   begins with the first reference note.
8. Press **Stop** or let the karaoke end to see the final result and local best.

## How the score is calculated

- Each reference note is compared with the microphone pitch frame by frame.
- Octaves are folded by default: the correct pitch class in any octave counts.
- Every frame in a note counts, including missed or silent frames, so stopping
  halfway through a phrase is not free.
- The total is the percentage of hit frames; the best score is stored locally.
- **Notes hit** counts notes where at least half of the scored frames matched.

The reference analyser skips silence and low-confidence frames, smooths the
pitch contour and groups stable semitones into notes. Notes outside the normal
lead-vocal range are discarded.

## Privacy and files

- Microphone audio is not recorded or uploaded.
- The generated reference is cached in `Documents\Ruse\Scores`.
- The local best score is stored next to that cache.
- Score files are not included in support bundles.

## Limitations

- Scoring needs a vocal stem; it will not invent a melody from a karaoke or
  instrumental mix.
- Backing vocals and harmonies in the vocal stem can produce extra reference
  notes. A cleaner vocal stem gives a better score.
- Speaker bleed can confuse pitch detection. Use headphones or a directional
  microphone.
- Only pitch is scored in this version. Timing is inherent in the frame
  coverage, but there is no separate rhythm or expression score.
- The generated reference is a practice aid, not a professional vocal
  assessment.
