# Changelog

## [Unreleased]

## [0.4.0] - 2026-12-13

Adds Chinese and Japanese, a new launcher with screen pictures, and toolbars in the viewer.

- **Chinese and Japanese**: The Windows and Linux apps are available in Simplified Chinese and Japanese and follow the system language. **Language** in Settings picks one; it applies after a restart.
- **New launcher**: A resizable window with **All Macs**, **Recent**, **Nearby** and **On Tailscale**, search, and a gallery or list layout. **All Macs** lists each Mac once, with a green dot when it's on the network now. Signing in moved to a dialog that stays open while it connects, so a wrong password or address can be fixed in place.
- **Screen pictures**: A saved Mac's card shows its screen from your last session. While you're connected, a picture is saved every 30 seconds in the `pictures` folder next to the settings; turning off **Screen pictures** in Settings deletes them all, and **Forget** deletes that Mac's.
- **Viewer toolbar**: The common controls are now buttons in the Windows title bar, and the full-screen bar can be pinned. The Linux viewer gets a toolbar, hidden in full screen.
- **Fixes**:
  - A login saved with an IPv6 address and a port other than 5900 kept its port when reopened or edited; before, it was turned into a different address on port 5900.
  - Windows: **Edit** sometimes cleared the saved password it had just filled in.
  - Connecting to a Mac right after disconnecting from it brought back the closing window instead of connecting, and could quit the app when that window finished closing.
  - Linux: **Forget** right before quitting now still deletes the saved password from the keyring.
  - Linux: the disconnected viewer's button says **Sign in…**, since it opens the sign-in dialog; it said **Reconnect**. Dialogs put the main button on the right.

## [0.3.0] - 2026-12-11

Adds a Linux app (preview), native Windows on ARM, and Macs found on your network and tailnet, and reworks clipboard sync.

- **Clipboard**: Windows images up to 24 MB transfer when copied. Win+V history picks sync, and copying files shows a reminder to drag them into the viewer. A failed attempt to enable sync no longer switches it off permanently.
- **Smoother Match window resizing**: After you resize the window, the old picture stays on screen while the Mac changes resolution, instead of a blank or out-of-date moment, then stretches into the new shape over a quarter second while the new picture fades in, like a screen rotation. When the Mac restarts video at the same size, the old picture stays until video is back and then fades into it. With Windows' **Animation effects** off, or GNOME's animations off on Linux, the new picture replaces the old one without the animation. Like the old picture after a resize, the picture that stands in during the change ignores clicks.
- **Match window without High-Performance mode**: When the Mac refuses High-Performance mode, it keeps its own screen and can't resize it, so the black bars beside the picture stayed with no explanation. The viewer now says so, and greys out **Match window** as "Match window (needs High-Performance mode)" for that session. Fullscreen on a screen with the Mac's shape avoids the bars.
- **Macs on Tailscale**: When Tailscale is connected, the launcher also lists the Macs on your tailnet that have Screen Sharing on, under **On Tailscale**, from the Tailscale command line; a Mac already under **Nearby** is listed once. `orchardscreen-cli discover` includes them.
- **Windows on ARM**: Download the native `win-arm64.zip` for Windows on ARM PCs such as the Surface Pro 11. HEVC video decodes in software.
- **Linux (preview)**: Download the Linux app for x64 or arm64, extract the tarball and run `orchardscreen`. It has the same launcher as Windows (**Nearby**, **Recent**, the sign-in form, settings) and shows the Mac's screen, fitted to the window, with keyboard, pointer and scroll input; keys type the characters of your keyboard layout (dead keys follow the US layout, and AltGr characters can't be typed yet). HEVC 4:4:4 video is decoded in software with the bundled FFmpeg, and Mac audio plays through PulseAudio or PipeWire. Text and image clipboard sync works both ways (a Linux copy is sent when you switch to the viewer; Mac images need a PNG version, which screenshots and most apps provide), and Mac password copies carry the hint that keeps them out of clipboard managers' history. Drag files or folders onto the Mac screen to copy them, with the same progress card as Windows. **Match window** resizes the Mac's virtual display as you resize the window, at 2× Retina from 150% display scaling. Passwords go to the desktop keyring through `secret-tool` when it's installed.
- **Nearby Macs**: The launcher lists the Macs on your local network that have Screen Sharing on, under **Nearby**, as the Mac's Screen Sharing app does. Click one to sign in; a Mac with a saved login connects like its **Recent** card, also when that login was saved through Tailscale. A login saved by a local IP address opens only from a card at that address with the same Mac name; otherwise only the user name is filled in, since the address may now belong to another Mac. Nearby uses multicast DNS (UDP 5353) on the LAN. Tailnet Macs appear under **On Tailscale**. For a Mac reachable only through another VPN, enter its address. `orchardscreen-cli discover` prints the same list.
- Both READMEs now link to the [OrchardScreen project page](https://home.pwq.cat/projects/orchardscreen) for setup instructions and the story behind the client.
- **Multiple Mac displays**: When the Mac has more than one display, such as an external monitor or another app's virtual display, clicks, scrolling, and dropped files in HEVC video now land where you point. Before, they were stretched across all the Mac's displays and missed. After a resize from **Match window**, the old picture ignores clicks until the new one appears.
- **Mac's main display**: The new **Mac display** option **Mac's main display** shows the Mac's existing main display at its own resolution instead of adding a virtual display. Use it when the Mac already has the displays you want, such as a monitor or another app's virtual displays: those stay online, while a Screen Sharing virtual display would push all but one of them offline. **Match window** isn't available in this mode. The setting was called **Mac desktop size**.
- **Pointer across displays**: When the Mac has more than one display, **Move pointer across displays** (`Ctrl+Alt+Shift+P`) lets the Windows mouse move the Mac pointer onto every display, not only the one in the window. It needs HEVC video. The window draws the Mac pointer while it's on the display shown, and the Windows pointer stays visible at the window's center. Press the shortcut again, release the keyboard, or switch windows to get the Windows pointer back.
- **Fixes**: Closing the viewer no longer freezes the window if the Mac stops accepting data during a file copy or clipboard transfer. Dragging files in from a slow drive no longer freezes the viewer. A second drop no longer times out behind an earlier copy, and cancelling right after a copy finishes no longer reports it as cancelled.
- **Standard screen updates with several displays**: Without HEVC video, the window shows the session's display instead of waiting forever for a picture of all the Mac's displays.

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
