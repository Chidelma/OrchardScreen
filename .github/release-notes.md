Initial pre-release of **OrchardScreen** — an open-source, native Windows client for macOS Screen Sharing.

- **Zero Mac install**: Connects to macOS Screen Sharing with SRP login and AES-128 encrypted control. No third-party accounts or relay servers; headless Macs work without an HDMI dummy plug.
- **High-Performance media**: HEVC 4:4:4 video (NVIDIA NVDEC or software decode) and AAC-ELD audio over SRTP/UDP, falling back to standard RFB when needed.
- **Native experience**: Dynamic Retina virtual displays (or 1080p / 4K presets), native two-axis smooth scrolling, automatic text/image clipboard sync, and configurable `Command`/`Option` mapping.

### Setup & requirements

Extract the entire ZIP and run `OrchardScreen.exe` (includes the .NET and Windows App SDK runtime components it uses).

- **Windows**: Windows 10 version 2004 (build 19041) or later, or Windows 11, on x64.
- **Mac**: Screen Sharing enabled; Apple Silicon + macOS 14+ for High-Performance mode.
- **Network**: Direct **TCP 5900** and **UDP 5900–5901** (LAN, Tailscale, WireGuard, ZeroTier).

This build is unsigned. If SmartScreen warns, choose **More info → Run anyway** (verify with `SHA256SUMS.txt`). Allow inbound UDP if Windows Firewall prompts.

### Third-party notices

- Bundled Microsoft Windows App SDK components (Base, Foundation, InteractiveExperiences and WinUI) are subject to the Microsoft Software License Terms in `licenses/Microsoft.WindowsAppSDK.WinUI-LICENSE.txt` in the ZIP.
- Exact FFmpeg and NVDEC header sources are attached to the [FFmpeg 8.1.4-2 release](https://github.com/shenxianovo/OrchardScreen/releases/tag/ffmpeg-8.1.4-2).
