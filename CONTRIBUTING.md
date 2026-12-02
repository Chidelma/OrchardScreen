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

Push an annotated tag `vX.Y.Z` whose message lists the changes (`git tag -a vX.Y.Z -F notes.md`). The release workflow builds the portable ZIP and creates a draft release whose notes are the tag message followed by [.github/release-notes-common.md](.github/release-notes-common.md). Check the draft, then publish it on GitHub.
