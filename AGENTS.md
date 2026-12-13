# Agent rules for OrchardScreen

## Clean room

- Never inspect, reference, or port source code of iShareScreen, MacCanvas, or any other Apple Screen Sharing extension implementation (including browsing, `curl`, `gh`, search snippets, or quoting from memory).
- Allowed sources: `.ref/apple_vnc_rfc.md` (local copy, never commit), live tests on a Mac, macOS logs, Apple's own binaries/frameworks, public standards (RFCs, X11 keysyms), and SDK docs/sources for Windows, Linux, .NET, Avalonia, Vortice, and FFmpeg. When uncertain, test live, inspect Apple's binaries, or ask.

## Everyday machines

- The test Mac and Windows desktop are in everyday use. Never print, log, or write `ORCHARDSCREEN_PASSWORD` to disk; never send visible input outside the CLI safety guards; never launch windowed programs on Windows unless the user asks for it in the current conversation.
- Build and test Windows projects from the Mac via `scripts/win run '<PowerShell>'`.

## Changelog

- Keep `CHANGELOG.md` in English, grouped under `### Added`, `### Changed`, and `### Fixed`, using concise single-line user-facing bullets.
