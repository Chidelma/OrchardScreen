# RfbDesk

An open-source, native Windows client for macOS Screen Sharing.

Turn on Screen Sharing on the Mac, then connect from Windows by IP address or hostname (a Tailscale address works). Nothing gets installed on the Mac, and there are no accounts or relay servers. The goal is to make Windows-to-Mac feel like Mac-to-Mac: low-latency video, audio, keyboard and mouse control, automatic two-way clipboard sync, and virtual displays.

## Protocol

macOS Screen Sharing is built on RFB ([RFC 6143](https://www.rfc-editor.org/rfc/rfc6143)) and adds Apple's own extensions:

| Layer | Contents |
|---|---|
| Standard RFB | TCP 5900, framebuffer updates, key and pointer events |
| Apple extensions | macOS account authentication (SRP), AES-128 encrypted control channel, virtual displays, clipboard |
| Apple media transport | HEVC 4:4:4 video and AAC-ELD audio over SRTP/UDP |

RfbDesk is written from protocol facts in the reverse-engineered [Apple VNC High-Performance Extension](https://github.com/renegadelink/iShareScreen/blob/main/docs/apple_vnc_rfc.md) document. It does not copy or translate code from AGPL implementations such as iShareScreen or MacCanvas.

## Stack

| Part | Choice |
|---|---|
| Protocol, session | C# / .NET, no UI dependency |
| UI | WinUI 3 |
| Video | FFmpeg (LGPL build) decoding, Direct3D 11 rendering |
| Audio | FDK AAC decoding (AAC-ELD-SBR), WASAPI playback |

## Roadmap

| Milestone | Delivers | Status |
|---|---|---|
| M1 Protocol prototype | Authenticate, encrypted control channel, first frame saved to PNG from a CLI | Done |
| M2 Windows viewer | WinUI window, framebuffer rendering, keyboard and mouse | Done |
| M3 Media | HEVC video and audio over SRTP/UDP | |
| M4 Native experience | Automatic clipboard sync (text and images), dynamic resolution | Clipboard done |
| M5 Release | Portable ZIP on GitHub Releases, then MSIX | |

## Layout

```
src/RfbDesk.Protocol/         protocol library (net11.0)
src/RfbDesk.Cli/              development CLI
src/RfbDesk.App/              WinUI 3 viewer (Windows only)
tests/RfbDesk.Protocol.Tests/
tests/RfbDesk.App.Tests/      viewer logic and offscreen D3D11 rendering (Windows only)
scripts/win                   sync to a Windows machine and run commands there
docs/media-negotiation.md     High Performance media negotiation, observed with `rfbdesk-cli relay` and `--probe-media`
docs/video-pipeline.md        HEVC decode and display design, with decoder measurements
```

`dotnet test` at the root covers the protocol library and the CLI on any OS. Build the viewer on Windows with `dotnet build src/RfbDesk.App`. Contributors and coding agents: read [AGENTS.md](AGENTS.md) first.

For viewer video decoding, run `scripts/fetch-ffmpeg.ps1` before building.

## Connection metrics

The viewer saves one local sample per second while connected. The **Save connection metrics on this PC** checkbox in the launcher applies to future connections. Run `rfbdesk-cli metrics` on Windows to summarize retained sessions, or pass an exported metrics directory or session file. See [Connection metrics](docs/connection-metrics.md) for the sample fields and their units.

## License

[MIT](LICENSE). Third-party codecs keep their own licenses.
