# Agent rules for OrchardScreen

OrchardScreen is MIT-licensed, so it must stay a clean-room implementation.

## Clean room

| Allowed | Not allowed |
|---|---|
| `.ref/apple_vnc_rfc.md`, the protocol document (a local copy, not committed) | Source code of iShareScreen, MacCanvas, or any other implementation of Apple's Screen Sharing extensions, in any form: browsing, `curl`, `gh`, search result snippets, or quoting from memory |
| Live tests against a real Mac, and macOS's own logs | Linking to, citing, or porting that source code |
| Static analysis and runtime tracing of Apple's own binaries: `screensharingd`, `ScreensharingAgent`, Screen Sharing.app, and their frameworks and helpers | |
| Public standards (RFCs, X11 keysyms), and SDK docs and sources for Windows, .NET, Vortice, and FFmpeg | |

When the document doesn't settle a question, find out with a live test or by analyzing Apple's binaries, or stop and ask. Don't look it up in someone else's implementation.

## Live tests

- The test Mac is the owner's everyday machine.
- The password comes from the `ORCHARDSCREEN_PASSWORD` environment variable. Never print it, log it, or write it to a file.
- Only send input with no visible effect: a pointer move that is put back afterwards, or a lone modifier key. Before doing so, check that nobody is using the Mac: `HIDIdleTime` should be over 60 seconds.
- Drag-and-drop and file-copy tests are the exception: they may press the mouse button and create files, but only inside `~/OrchardScreenDropTest`. Delete what they create afterwards.

## Build

- `dotnet test` builds and tests the protocol library and the CLI. It works on macOS and Windows.
- `src/OrchardScreen.Windows` (WinUI 3) and `tests/OrchardScreen.Windows.Tests` build only on Windows. Use `scripts/win run '<PowerShell>'` from the Mac.
- The Windows desktop is in use. Don't start windowed programs there.
