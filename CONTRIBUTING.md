# Contributing

## Pull requests

- Keep changes focused and add or update tests where practical (`TreatWarningsAsErrors` is enabled).
- Only submit original code compatible with the [MIT license](LICENSE).
- Use [Conventional Commits](https://www.conventionalcommits.org/) for commit titles (e.g. `fix(input): ...`, `feat(viewer): ...`).

## Build and test

Requires the **.NET 11 SDK**.

```sh
dotnet test
```

On Windows x64:

```powershell
./scripts/fetch-ffmpeg.ps1
dotnet build src/OrchardScreen.Windows
dotnet test --project tests/OrchardScreen.Windows.Tests
```

For live CLI probes against a Mac, pass the password via `ORCHARDSCREEN_PASSWORD` instead of command-line arguments.

## Bug reports

Use the [bug report form](.github/ISSUE_TEMPLATE/bug_report.yml) and include OrchardScreen version, Windows build and GPU, Mac chip and macOS version, network path (LAN / Tailscale / etc.), and, for performance or audio problems, a connection metrics summary: turn on **Settings → Save connection metrics**, reproduce, then click **Copy last session summary**. Metrics hold numeric timing and state only, never screen contents or credentials.

To read raw metrics files, run `dotnet run --project src/OrchardScreen.Cli -- metrics [directory | file.jsonl] [--session <id-prefix>] [--last N] [--timeline]`. The CLI is a development tool and is not part of the release ZIP.

## Releases

Releases are driven by [CHANGELOG.md](CHANGELOG.md). Keep ongoing changes under `## [Unreleased]`; to ship a version, move them under `## [X.Y.Z] - YYYY-MM-DD` (or a SemVer prerelease such as `## [0.2.0-beta.1] - YYYY-MM-DD`), set the matching `<Version>` in [Directory.Build.props](Directory.Build.props), and push to `main`.

When the top version in `CHANGELOG.md` has no matching `vX.Y.Z` tag yet, the release workflow validates the version, runs tests, packages the portable ZIP, and publishes the GitHub Release (marking SemVer prereleases with `--prerelease`) with that section followed by [.github/release-notes-common.md](.github/release-notes-common.md).
