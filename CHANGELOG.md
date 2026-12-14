# Changelog

## [Unreleased]

## [0.4.1] - 2026-12-14

### Fixed
- Keep the viewer connected if saving launcher usage fails after the window opens
- Keep Match Window responsive when the Mac acknowledges a resize without reporting a new size

## [0.4.0] - 2026-12-13

### Added
- Simplified Chinese and Japanese UI on Windows and Linux, with a **Language** option in Settings
- Resizable launcher with **All Macs**, **Recent**, **Nearby**, **On Tailscale**, search, and gallery/list layouts
- Screen previews on saved Mac cards, refreshed during sessions and toggleable in Settings
- Viewer toolbar in the Windows title bar (pinnable in full screen) and Linux window

### Changed
- Move sign-in to a dialog that stays open while connecting so errors can be fixed in place
- Linux: rename the disconnected viewer button to **Sign in…** and align primary dialog buttons right

### Fixed
- Keep non-5900 ports on saved IPv6 logins when reopening or editing
- Windows: stop **Edit** from clearing the filled-in saved password
- Prevent reconnecting right after disconnect from reviving the closing viewer or exiting the app
- Linux: delete the saved keyring password on **Forget** even right before quitting

## [0.3.0] - 2026-12-11

### Added
- Linux app preview (`linux-x64`, `linux-arm64`) with launcher, software HEVC 4:4:4 video, PulseAudio/PipeWire audio, clipboard sync, file drop, **Match window**, and `secret-tool` keyring support
- Native Windows on ARM build (`win-arm64.zip`, software HEVC decode)
- **Nearby** (mDNS) and **On Tailscale** Mac discovery in the launcher and `orchardscreen-cli discover`
- **Mac's main display** option under **Mac display** (renamed from **Mac desktop size**) to view the existing main display without adding a virtual one
- **Move pointer across displays** (`Ctrl+Alt+Shift+P`) in HEVC mode for multi-display Macs

### Changed
- Sync Windows clipboard images up to 24 MB on copy, support Win+V history picks, and remind to drag files instead of copying them
- Cross-fade **Match window** resizes and video restarts smoothly (instant swap when OS animations are off) while ignoring clicks during transitions
- Explain and disable **Match window** for the session when the Mac refuses High-Performance mode
- Link both READMEs to the [OrchardScreen project page](https://home.pwq.cat/projects/orchardscreen)

### Fixed
- Align clicks, scrolling, and file drops accurately in HEVC video on multi-display Macs
- Show the session's display over standard RFB when the Mac has multiple displays
- Prevent a failed clipboard sync start from disabling sync permanently
- Prevent viewer freezes when closing during stalled transfers or dragging files from a slow drive
- Prevent back-to-back file drops from timing out and stop post-completion cancels from reporting as cancelled

## [0.2.1] - 2026-12-05

### Fixed
- Automatically retry HEVC video and audio on the same connection after packet loss instead of staying on RFB until reconnect

## [0.2.0] - 2026-12-03

### Added
- Drag-and-drop file and folder copy from Windows to the Mac with a progress and cancel card

### Changed
- Sync Windows clipboard text immediately without switching windows, transfer images on paste, skip excluded content, and keep the last copy on close or sleep

### Fixed
- Stop **Disconnect** in the viewer menu from crashing the app

## [0.1.1] - 2026-12-02

### Added
- **About** section in Settings and a one-time GitHub star prompt after five connection days
- **Copy last session summary** in Settings for bug reports

### Changed
- Use the Windows low-latency shared audio path when the output device needs no resampling
- Lock the launcher window size and sharpen the title bar icon across display scales
- Turn off **Save connection metrics** by default, include audio in the final sample, and switch to a new format (v0.1.0 files are no longer read)

### Fixed
- Fix Windows → Mac clipboard copies being dropped when read before the source app finished writing

## [0.1.0] - 2026-12-02

### Added
- Initial Windows client for macOS Screen Sharing with SRP login, AES-128 control encryption, and zero Mac install (headless-ready)
- High-Performance HEVC 4:4:4 video (NVDEC or software decode) and AAC-ELD audio over SRTP/UDP, with standard RFB fallback
- Dynamic Retina virtual displays (plus 1080p / 4K presets), two-axis smooth scrolling, text/image clipboard sync, and configurable `Command`/`Option` mapping
