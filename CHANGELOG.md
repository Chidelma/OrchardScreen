# Changelog

## [Unreleased]

- **Multiple Mac displays**: When the Mac has more than one display, such as an external monitor or another app's virtual display, clicks, scrolling, and dropped files in HEVC video now land where you point. Before, they were stretched across all the Mac's displays and missed. After a resize from **Match window**, the old picture ignores clicks until the new one appears.

## [0.2.1] - 2026-12-05

Gets HEVC video back automatically after packet loss.

- **Video**: When packet loss ends HEVC video, the viewer no longer stays on slower framebuffer updates until you reconnect. It retries HEVC video and audio on the same connection after 15 seconds, then less often, up to every 5 minutes. A retry that fails can pause the picture for a few seconds before framebuffer updates continue.

## [0.2.0] - 2026-12-03

Adds copying files to the Mac by drag and drop, and makes clipboard sync work without switching windows.

- **Clipboard**: Text copied in Windows is ready to paste on the Mac immediately. Images transfer when pasted, including screenshots copied before connecting. The viewer skips content that Windows apps exclude from clipboard monitoring. It tries to keep the last copy available to paste when you close it or Windows goes to sleep.
- **File copy**: Drag files or folders from Windows onto the Mac screen to copy them to where you drop them, such as a Finder window or the desktop. A card at the bottom right shows progress and can cancel the copy.
- **Fixes**: Choosing **Disconnect** from the viewer menu no longer crashes the app.

## [0.1.1] - 2026-12-02

Fixes clipboard sync from Windows, lowers audio latency where the device allows it, and reworks connection metrics.

- **Clipboard**: Fixed a Windows → Mac copy that was never sent when the viewer read it before the source app had finished writing it, as can happen with screenshot tools. The Mac kept the previous clipboard.
- **Audio**: Uses the Windows low-latency shared audio path when the output device can play the stream without resampling.
- **Launcher**: The window has a fixed size; stretching it no longer misaligns the page. The title bar icon is sharp at every display scale.
- **About**: Settings has an About section with the version, a GitHub link and an issue link. After you have connected on five different days, the launcher shows a one-time star prompt at the bottom. It stops after you click or close it, or after three launches. The count stays in `settings.json` on this PC.
- **Connection metrics**: Off by default, including for existing installs; turn on **Save connection metrics** in Settings when troubleshooting. Files use a new format, and the final sample of a session now includes audio. **Copy last session summary** copies a text summary to attach to a bug report. Files from v0.1.0 are no longer read.

## [0.1.0] - 2026-12-02

Initial pre-release of **OrchardScreen** — an open-source, native Windows client for macOS Screen Sharing.

- **Zero Mac install**: Connects to macOS Screen Sharing with SRP login and AES-128 encrypted control. No third-party accounts or relay servers; headless Macs work without an HDMI dummy plug.
- **High-Performance media**: HEVC 4:4:4 video (NVIDIA NVDEC or software decode) and AAC-ELD audio over SRTP/UDP, falling back to standard RFB when needed.
- **Native experience**: Dynamic Retina virtual displays (or 1080p / 4K presets), native two-axis smooth scrolling, automatic text/image clipboard sync, and configurable `Command`/`Option` mapping.
