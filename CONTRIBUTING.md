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

Use the [bug report form](.github/ISSUE_TEMPLATE/bug_report.yml) and include OrchardScreen version, Windows build and GPU, Mac chip and macOS version, network path (LAN / Tailscale / etc.), and relevant local metrics from `%LOCALAPPDATA%\OrchardScreen\metrics\` when applicable (numeric timing and state only — no screenshots or credentials).
