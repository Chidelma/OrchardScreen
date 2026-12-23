# Contributing to OrchardScreen

Thank you for your help. This page explains how to send a change to this repository.

## Before you start

- Read the clean room rules in [AGENTS.md](AGENTS.md). Do not look at, copy or port code from other clients of Apple's Screen Sharing extension. This rule holds for every change.
- For a large change, open a small pull request first and describe the plan in it.
- This repository is a fork. Bugs that also happen in the original project can be reported in [its issue tracker](https://github.com/shenxianovo/OrchardScreen/issues).

## Branches

1. Fork the repository and create a branch from `develop`, for example `fix/clipboard-image` or `feat/new-option`.
2. Open the pull request into `develop`. The `main` branch holds released versions.

## Build and test

The [Development section of the README](README.md#development) lists the tools and the build commands. Run the tests before you open a pull request:

```sh
dotnet test
```

This covers the shared code and the Linux app. If you change the Windows app, also run the Windows tests, on Windows:

```powershell
dotnet test --project tests/OrchardScreen.Windows.Tests -r win-x64 -p:Platform=x64
```

With Node.js installed, you can also run the repository check that CI runs. It finds broken links in the docs, user interface text outside the resource files, and code that could print a password:

```sh
node scripts/repo-guard.mjs
```

CI runs the tests on Linux, macOS and Windows for every pull request.

## Style

- Commit titles follow `type: summary` or `type(scope): summary`, for example `fix(windows): keep the saved password`. The types are `feat`, `fix`, `docs`, `style`, `refactor`, `perf`, `test`, `build`, `ci`, `chore` and `revert`.
- Text that users see belongs in the `Strings` resource files in `src/OrchardScreen.Desktop/Resources`, in English, Simplified Chinese and Japanese.
- Add a short line for changes that users notice under `## [Unreleased]` in [CHANGELOG.md](CHANGELOG.md).
- Never put passwords, real host names or real addresses into code, tests, logs or screenshots.

## Conduct and license

Please follow the [code of conduct](CODE_OF_CONDUCT.md). Contributions are made under the [MIT license](LICENSE) of this project.

Do not report security problems in a public issue or pull request. See [SECURITY.md](SECURITY.md).
