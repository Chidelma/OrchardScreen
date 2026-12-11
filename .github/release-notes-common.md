### Setup & requirements

| Download | Run | Requirements |
|---|---|---|
| `win-x64.zip` or `win-arm64.zip` | Extract the ZIP and open `OrchardScreen.exe` | Windows 10 version 2004 (build 19041) or later, or Windows 11. The Windows App SDK runtime is included. |
| `linux-x64.tar.gz` or `linux-arm64.tar.gz` | Extract with `tar -xzf` and run `./orchardscreen` from the extracted directory | glibc 2.35+, Fontconfig, ICU and X11 or XWayland. For sound, install the PulseAudio client library and use PulseAudio or PipeWire with PulseAudio support. Install `secret-tool` (`libsecret-tools` on Ubuntu) to remember passwords. |

Enable **Screen Sharing** on the Mac. High-Performance mode requires Apple Silicon and macOS 14 or later. Allow direct **TCP 5900** and **UDP 5900–5901** between the client and Mac.

Verify your download with `SHA256SUMS.txt`. Windows builds are unsigned. If SmartScreen prompts, choose **More info → Run anyway**. Allow inbound UDP if Windows Firewall prompts.

### Third-party notices

Each archive includes `THIRD-PARTY-NOTICES.txt` and a `licenses/` directory. Windows App SDK components are subject to the Microsoft Software License Terms in `licenses/Microsoft.WindowsAppSDK.WinUI-LICENSE.txt`. Exact FFmpeg sources and the NVDEC headers used on Windows x64 are attached to the [FFmpeg source release](https://github.com/shenxianovo/OrchardScreen/releases/tag/{{FFMPEG_TAG}}).
