# OrchardScreen architecture

When a user turns on **Match Window**, the Windows and Linux controls both call
`ViewerViewModel.SelectMatch`. Each window measures its own viewport after the resize
timer fires. The view model sends the size through `RfbSession` and waits for the Mac's
reply. A second resize during that wait replaces the desired size. A reply can release
the next request even when it carries no new geometry.

## Projects

An arrow means a direct project reference.

```mermaid
flowchart LR
    Windows --> Desktop
    Linux --> Desktop
    Desktop --> Media
    Desktop --> Diagnostics
    Desktop --> Client
    Media --> Client
    Windows --> Media
    Windows --> Client
    Windows --> Diagnostics
    Linux --> Media
    Linux --> Client
    Cli --> Client
    Cli --> Diagnostics
```

| Project | Responsibility |
| --- | --- |
| Client | Discovery, RFB, wire records, media transport, clipboard messages and uploads |
| Media | Audio playback, decoding, video strips and the callbacks that report media timing |
| Diagnostics | Metrics records, segment I/O and summaries shared with the CLI |
| Desktop | Shared window state, settings, hosts, session lifetime, input, clipboard sync, file transfer, localization and metrics collection |
| Windows, Linux | WinUI and Avalonia windows, credentials, native input, clipboard access, audio outputs and rendering |
| Cli | Protocol probes, relay, captures and metrics commands |

The CLI can read session summaries without loading a UI framework or FFmpeg. The
desktop metrics recorder implements `IMediaMetrics` and writes through Diagnostics.
Audio workers report exceptions to the window, which selects localized user-facing text.

## State and lifetime

1. [LauncherViewModel](../src/OrchardScreen.Desktop/Launcher/LauncherViewModel.cs)
   owns navigation, discovery results, filtering, login progress and the form's identity.
   The native controls and credential stores handle passwords. A settings edit patches
   the latest settings so it preserves changes made in another window.
2. [LauncherConnection](../src/OrchardScreen.Desktop/Launcher/LauncherConnection.cs)
   owns a candidate connection until the window opens successfully. Recording usage
   happens after that handoff. Cancellation leaves the form available for another attempt.
3. [ViewerViewModel](../src/OrchardScreen.Desktop/Display/ViewerViewModel.cs)
   lives for one window. Each attachment subscribes to a single session. A queued
   callback checks that its session is still current before touching window state.
4. [SessionScope](../src/OrchardScreen.Desktop/Sessions/SessionScope.cs)
   owns one connection, its reader, media retry, audio and optional metrics recorder.
   Detaching stops new input while queued key releases can still reach the Mac.
   The last metrics row includes the final audio samples.
5. [ClipboardSession](../src/OrchardScreen.Desktop/Clipboard/ClipboardSession.cs)
   keeps a worker for the window and replaces its binding on reconnect. Turning sync
   off revokes permission for queued work. [PictureSchedule](../src/OrchardScreen.Desktop/Hosts/PictureSchedule.cs)
   similarly checks the active writer before scheduling the next capture.

The shared view models use CommunityToolkit.Mvvm. Windows uses compiled `x:Bind`
and routes card actions by stable ID across the WinRT boundary. Linux uses compiled
Avalonia bindings. Focus, window placement, UI timers and native callbacks stay in
the views. Frames move directly from the session and decoder to the renderer.

## Tests

`dotnet test` covers Client, Desktop, Media and the headless Linux UI. Shared
codec samples live in `tests/Fixtures/Media`. The Windows suite runs separately
with the Windows App SDK. CI also publishes NativeAOT packages to check linking,
embedded translations and license notices.
