# Code signing

**The installer, the app and its updates are not code-signed.** Windows SmartScreen shows an
"unknown publisher" warning when you run the installer. An application for free signing through
SignPath Foundation was declined in 2026, and there is no paid certificate at the moment.

You can still check that a download really comes from this repository.

## How releases are built

- [GitHub Actions](.github/workflows/release.yml) builds every release, started only by pushing a
  `v*.*.*` tag to this repository - never from a local machine or a fork.
- Since release 1.1.0, every release has a `SHA256SUMS.txt` and a [GitHub Artifact Attestation].
  The README's "Verifying a release" section shows how to check them.

The attestation proves that the file you downloaded was built by this repository's release workflow
from a specific tagged commit, and was not changed afterward. It is not a code signature: Windows
doesn't look at it, so it does not remove the SmartScreen warning. It is not a malware scan either.

## Automatic updates

On startup, the app asks GitHub's Releases API for a newer version and downloads it in the
background with [Velopack](https://velopack.io). The update is applied the next time you restart the
app. There is no confirmation prompt for this download. Updates only come from this project's own
GitHub Releases: the address `github.com/misonyah/VrcPhotoManager` is fixed in `App.xaml.cs`.

## Privacy

See [PRIVACY.md](PRIVACY.md).

[GitHub Artifact Attestation]: https://docs.github.com/en/actions/security-for-github-actions/using-artifact-attestations/using-artifact-attestations-to-establish-provenance-for-builds
