# Code signing policy

**Free code signing provided by SignPath.io, certificate by SignPath Foundation.**

Windows release binaries are Authenticode-signed through SignPath Foundation.
The signed artifacts are `Ruse.exe` and `Ruse.TtsHost.exe`. Upstream third-party
DLLs are not signed by this policy. The bundled stem separator
(`Assets/StemHost/demucs_mt.exe`) is an upstream third-party build and is
likewise not signed unless SignPath adds it to the file list. If Ruse later
ships an installer, the installer is signed by the same policy.

## Release process

1. A release is built from this public repository by the GitHub Actions
   workflow in `.github/workflows/release.yml` on GitHub-hosted Windows runners.
2. The workflow runs the engine self-tests and Web UI tests, then packages the
   ZIP with `scripts/package-ruse.ps1`.
3. The unsigned ZIP is uploaded as a GitHub Actions artifact and submitted to
   SignPath.
4. A project approver manually approves the signing request in SignPath.
5. SignPath signs the binaries with timestamping, and the signed ZIP is uploaded
   as a workflow artifact.
6. The signed artifact is published as a GitHub release. The release page
   includes the signing statement and a link to this policy.

The signing workflow requires these repository settings:

- Secret: `SIGNPATH_API_TOKEN`
- Variables: `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`,
  `SIGNPATH_SIGNING_POLICY_SLUG`, `SIGNPATH_ARTIFACT_CONFIGURATION_SLUG`

The workflow skips the signing step until `SIGNPATH_PROJECT_SLUG` is set, so
builds keep working before SignPath approval.

## SignPath configuration

- Artifact type: the ZIP produced by `actions/upload-artifact`.
- Artifact configuration root: `zip`.
- Files to sign: `Ruse.exe` and `Ruse.TtsHost.exe`.
- Do not sign upstream third-party DLLs with this certificate.
- Signing policy: release signing with manual approval for every request.

## Team and roles

This is a single-maintainer project. The owner acts as author, reviewer and
approver:

- Authors: [fer-RR](https://github.com/fer-RR)
- Reviewers: [fer-RR](https://github.com/fer-RR)
- Approvers: [fer-RR](https://github.com/fer-RR)

All contributors must use multi-factor authentication for GitHub. The SignPath
account used for signing must also use multi-factor authentication. Changes from
other contributors are reviewed before merge, and every signing request is
approved manually.

## Privacy

See [PRIVACY.md](../PRIVACY.md). Ruse does not upload audio, transcripts,
translations or TTS output. The optional LAN link and support reports are
described there.

## Uninstall

Ruse is distributed as a portable folder. Close it and delete that folder. To
remove local data as well, delete `Documents\Ruse`, `%APPDATA%\Ruse` and
`%LOCALAPPDATA%\Ruse`.

## Optional models

The signed package contains the MIT-licensed Ruse application and its bundled
dependencies. Optional model packs are downloaded separately by the user and are
not part of the signed ZIP. They keep their own licences, including CC-BY-4.0
(OPUS-MT), OpenRAIL (Supertonic), and GPL-3.0 with per-voice licences (Piper).
See `THIRD-PARTY-NOTICES.md` for the complete list.

## Verification

After downloading a release, check the signature:

```powershell
Get-AuthenticodeSignature .\Ruse.exe | Format-List Status, StatusMessage, SignerCertificate
```

The status should be `Valid` and the publisher should be the SignPath Foundation
certificate used for the release.
