# Privacy

Ruse runs on your PC. It does not upload your audio, transcripts, translations
or text-to-speech output to the Ruse project or to any analytics service.

## Audio and text

- Audio is captured, processed and routed locally.
- The optional Ruse-to-Ruse link sends audio and chat text directly to the peer
  you configure on your local network. That traffic is UDP/TCP on your LAN and
  is not end-to-end encrypted; use it only on a trusted network.
- The optional local control API listens on loopback only and requires a token
  stored under `%APPDATA%\Ruse`.
- Lyrics lookup is user-triggered: when no local lyrics file, tag or cache
  exists, Ruse sends the track's title, artist, album and duration to
  [LRCLIB](https://lrclib.net) to find a match. Nothing is sent in the
  background and audio is never uploaded.

## Models

- Speech, translation and text-to-speech models are downloaded from their
  upstream publishers (for example Hugging Face, GitHub and PyPI) after you
  choose to install them. They run locally.
- Downloads are checked against pinned SHA-256 hashes before use.
- Optional models can have their own licences and terms; see
  `THIRD-PARTY-NOTICES.md` and the model's upstream page.

## Support reports

A support report is sent only when you choose **Send bug report**. It can
include:

- diagnostics, sanitized logs and settings without secrets;
- device names and routes;
- the local LAN IP of network nodes;
- the note you write in the report dialog.

It excludes transcriptions, translations, text notes and TTS contents, and it
redacts local paths, email addresses, endpoint IDs and quoted log names. The
report is delivered to the Ruse support endpoint configured in the app.

## Local data

Settings, sessions, chains, templates, logs and downloaded models are stored in
`%APPDATA%\Ruse` and `%LOCALAPPDATA%\Ruse`. User content is stored in
`Documents\Ruse` by default. You can delete these folders at any time.

## Contact

Open an issue at <https://github.com/fer-RR/ruse/issues>.
