<p align="center">
  <img src="docs/images/OrchardScreen-512.png" width="88" height="88" alt="OrchardScreen">
</p>

<h1 align="center">OrchardScreen</h1>

<p align="center">Open-source Windows and Linux client for macOS Screen Sharing.</p>

<p align="center">
  <a href="https://github.com/shenxianovo/OrchardScreen/releases"><img src="https://img.shields.io/github/v/release/shenxianovo/OrchardScreen?include_prereleases&filter=v*&style=flat-square" alt="Release"></a>
  <a href="https://github.com/shenxianovo/OrchardScreen/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/shenxianovo/OrchardScreen/ci.yml?branch=main&style=flat-square&label=CI" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/shenxianovo/OrchardScreen?style=flat-square" alt="License"></a>
  <img src="https://img.shields.io/badge/Windows-10%2F11-0078D4?style=flat-square" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/Linux-preview-FCC624?style=flat-square" alt="Linux (preview)">
</p>

<p align="center">English | <a href="README.zh-CN.md">简体中文</a> · <a href="https://home.pwq.cat/projects/orchardscreen">Project homepage</a></p>

---

Turn on **Screen Sharing** on your Mac and connect from Windows or Linux over LAN or Tailscale. Nothing gets installed on the Mac, there are no third-party accounts or relay servers, and headless Macs work without an HDMI dummy plug.

Supports Apple's High-Performance mode — HEVC 4:4:4 video (NVIDIA NVDEC on Windows x64, software decode on all platforms), AAC-ELD system audio, dynamic Retina virtual displays, native two-axis smooth scrolling, two-way text/image clipboard sync, and drag-and-drop file copy to the Mac.

<!-- Add screenshot or demo GIF here -->

## Status

OrchardScreen is in active development and has not reached version 1.0. The Linux app is a preview.

This repository is a fork of [shenxianovo/OrchardScreen](https://github.com/shenxianovo/OrchardScreen), where the project started. The badges and download links on this page point to that repository. The newest release built from this fork is [v0.4.1](https://github.com/Chidelma/OrchardScreen/releases/tag/v0.4.1) (2026-12-14). Changes are listed in the [changelog](CHANGELOG.md).

## Download

1. On your Mac, turn on **Screen Sharing** (**System Settings → General → Sharing**).
2. Download the archive for your operating system and processor from [Releases](https://github.com/shenxianovo/OrchardScreen/releases). Each name starts with `OrchardScreen-v<version>-`.
3. Extract the entire archive and start the app as shown below. Pick your Mac under **Nearby** or **On Tailscale**, or enter its IP, `.local` hostname or Tailscale name. Sign in with your macOS login name and password. Windows stores saved passwords in Credential Manager.

| Download | Start | Requirements |
|---|---|---|
| `win-x64.zip` or `win-arm64.zip` | Open `OrchardScreen.exe` | Windows 10 2004+ or Windows 11 |
| `linux-x64.tar.gz` or `linux-arm64.tar.gz` | Extract with `tar -xzf`, then run `./orchardscreen` in the extracted folder | glibc 2.35+, Fontconfig, ICU and X11 or XWayland. For sound, install the PulseAudio client library and use PulseAudio or PipeWire with PulseAudio support |

| Requirement | Details |
|---|---|
| Mac | Screen Sharing enabled. High-Performance mode requires Apple Silicon + macOS 14+; older Macs fall back to standard RFB |
| Network | Direct **TCP 5900** and **UDP 5900–5901** (LAN, Tailscale, WireGuard, ZeroTier). TCP-only tunnels fall back to RFB. **Nearby** uses multicast DNS (UDP 5353) on the local network |

The Windows builds are unsigned: if Windows SmartScreen warns on first launch, choose **More info → Run anyway** (check `SHA256SUMS.txt`). Allow inbound UDP if Windows Firewall prompts.

## Windows usage

In the launcher, **All Macs** lists each Mac once, with a green dot when it's on the network now. The viewer's title bar has the common controls; the rest are in the **…** menu.

| Control | Behavior |
|---|---|
| `Ctrl+Alt+Shift+F` | Toggle full screen (hover at top center to show or pin the bar) |
| `Ctrl+Alt+Shift+M` | Session menu, including scaling, clipboard sync and modifier keys |
| `Ctrl+Alt+Shift+G` | Release or resume keyboard capture for local Windows shortcuts |
| `Ctrl+Alt+Shift+P` | Move the pointer across all Mac displays, not only the one in the window (several displays, HEVC video; the Windows pointer stays at the window's center). Press again, release the keyboard, or switch windows to get the Windows pointer back |
| **Match window** | Resizes the Mac virtual display to fit the window (2× Retina at ≥150% Windows scaling). Needs High-Performance mode, greyed out when the Mac refuses it; not available with **Mac's main display** |
| **Fit / Actual size** | Scale desktop to window (default) or display 1:1 physical pixels with scrollbars |
| **Modifier keys** | `Alt → Command, Win → Option` by position (default), or swap by key label |

Launcher **Settings**: **Language** follows Windows (English, Simplified Chinese or Japanese) unless you pick one, and applies after a restart. The display and video settings apply to new connections: **Mac display** (`Match window`, 1080p, 1080p Retina 2×, 4K, or `Mac's main display` to show the Mac's existing main display without adding a virtual display, e.g. when another app manages the Mac's displays), **HEVC video** (on), **Color depth** (32-bit / 16-bit for RFB updates), and **Save connection metrics** (off; when on, writes per-second timing to `%LOCALAPPDATA%\OrchardScreen\metrics\` for bug reports, and **Copy last session summary** copies a text summary). **Screen pictures** (on) applies at once: while connected, it saves a picture of the Mac's screen, at most 640 × 400, every 30 seconds for its card; turning it off deletes them all. Audio plays on the default Windows multimedia device.

## Linux (preview)

An x64 and arm64 app with the same launcher and settings, except connection metrics. HEVC 4:4:4 video is decoded in software, Mac audio plays through PulseAudio or PipeWire, and clipboard sync, drag-and-drop file copy and **Match window** work as on Windows. Differences:

- The viewer's toolbar hides in full screen: `Ctrl+Alt+Shift+F` exits and `Ctrl+Alt+Shift+M` opens the menu.
- The picture always fits the window; **Actual size** and `Ctrl+Alt+Shift+P` are Windows-only.
- The language follows `LANG`; Chinese and Japanese need a CJK font such as Noto Sans CJK.
- A Mac image needs a PNG version, which screenshots and most apps provide.
- Keys type the X keyboard layout's base and Shift levels; dead keys follow the US layout, and AltGr characters can't be typed yet.
- Install `secret-tool` (`libsecret-tools` on Debian and Ubuntu) to remember passwords in the desktop keyring.

## Security

| Layer | Mechanism |
|---|---|
| Login | macOS native Screen Sharing auth (security type 33): 4096-bit SRP-6a with PBKDF2-SHA-512 mutual proof. Legacy VNC password auth is never used, and your password is never sent over the network |
| TCP session | Apple's encrypted record layer (AES-128-CBC with sequence numbers and SHA-1 integrity checks) protects screen updates, input, clipboard sync, file transfers and media key exchange |
| Video & audio | High-Performance UDP streams use SRTP / SRTCP (AES-256-CTR with HMAC-SHA1-80 tags and replay protection), keyed over the encrypted TCP session |

There is no outer TLS layer or host key pinning: the initial handshake and `ServerInit` metadata (such as desktop name and initial size) are unencrypted, and Apple's TCP record layer predates modern AEAD ciphers. Do not expose port 5900 directly to the internet; on untrusted networks such as hotel Wi-Fi, connect over **Tailscale**, **WireGuard** or another VPN.

To report a security problem, see [SECURITY.md](SECURITY.md).

## Development

Install the **.NET 11 SDK**. On Linux, fetch the pinned libraries for this machine, run the tests, then launch the app (use `linux-arm64` on ARM):

```sh
scripts/fetch-ffmpeg.sh
dotnet test
dotnet run --project src/OrchardScreen.Linux -r linux-x64
```

On Windows, run the following in PowerShell 7. Use `win-arm64` and `ARM64` on Windows on ARM.

```powershell
./scripts/fetch-ffmpeg.ps1
dotnet build src/OrchardScreen.Windows -r win-x64 -p:Platform=x64
dotnet test --project tests/OrchardScreen.Windows.Tests -r win-x64 -p:Platform=x64
```

Then start `OrchardScreen.exe` from the build output under `src/OrchardScreen.Windows/bin/`.

On a Mac, `dotnet test` runs the shared tests without FFmpeg. The apps themselves run only on Windows and Linux.

Both fetch scripts verify the archive against `scripts/ffmpeg.sha256` and the bundled recipe against the checkout before installing in `third_party/ffmpeg/<rid>/`. To rebuild FFmpeg from source, run `scripts/build-ffmpeg.sh <rid> <empty-output-dir>` on Ubuntu 22.04. The recipe lists the required packages. Linux builds require a matching host architecture.

The projects and how they fit together are described in [docs/architecture.md](docs/architecture.md). To send a change, read [CONTRIBUTING.md](CONTRIBUTING.md).

Protocol: [RFC 6143](https://www.rfc-editor.org/rfc/rfc6143) + [Apple VNC High-Performance Extension](https://github.com/renegadelink/iShareScreen/blob/main/docs/apple_vnc_rfc.md).

## License

[MIT](LICENSE). Bundled component notices are listed in `THIRD-PARTY-NOTICES.txt` inside each release archive. Microsoft Windows App SDK components follow Microsoft Software License Terms (`licenses/Microsoft.WindowsAppSDK.WinUI-LICENSE.txt`); FFmpeg is LGPL 2.1+ with exact sources attached to the corresponding `ffmpeg-*` release.
