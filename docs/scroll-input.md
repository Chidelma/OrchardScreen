# Remote scrolling

A mouse notch at the default Windows setting of three lines sends one discrete three-line scroll to the Mac. A touchpad sample at one quarter of a notch produces seven or eight continuous points as fractional movement accumulates. A positive Windows horizontal delta scrolls the remote page to the right. Both paths use the native Screen Sharing scroll message.

## Windows input mapping

The picture surface's WinUI `PointerWheelChanged` handler reads `MouseWheelDelta`, `IsHorizontalMouseWheel` and `PointerDeviceType`. It uses the Windows line setting for vertical movement and the character setting for horizontal movement.

`WM_MOUSEHWHEEL` (`0x020E`) carries a signed delta in the high word of `wParam` (positive to the right), with signed screen-pixel coordinates in `lParam`. The picture handler already receives element-relative coordinates in DIPs. It is the viewer's single scroll input path, so a routed event cannot be forwarded a second time by the top-level window subclass.

| WinUI input | Unit and distance sent to the Mac |
|---|---|
| Mouse, a whole multiple of 120 | Discrete lines, `delta / 120 × setting` |
| Touchpad, or Mouse with a delta that is not a multiple of 120 | Continuous points, `delta / 120 × setting × 10` |
| Zero setting | Disables the axis and clears its accumulated fraction |

The factor of ten is the measured Quartz point delta of a native one-line event. Fractional points accumulate separately for each axis and WinUI device category. Reversing direction discards the residual fraction on that path. Once the sample produces a whole point or line, the viewer sends one scroll event. The Windows settings reader uses 3 when the system query fails, translates the page-scroll sentinel to 10 and caps other values at 100.

## Native Screen Sharing message

Twelve labelled synthetic Quartz scroll inputs were delivered to Screen Sharing.app on macOS 27.2.1. The native client encoded all twelve as `0x17` in the decrypted relay capture. They covered positive and negative line and point deltas, horizontal movement, both axes together and a repeated input. The repeat produced the same bytes. Older captures also contain `0x10` encrypted input events (§8.2) with unknown originating gestures. Physical mouse and touchpad gesture capture remains unverified.

One AES-encrypted control record carries the entire 58-byte scroll message, including both axes. Decrypting the record exposes the deltas directly after the `0x17` header. All multibyte fields are big-endian. Offsets below are decimal.

| Offset | Field | Value or unit |
|---|---|---|
| 0, 1 | Type, zero byte | `17 00` |
| 2 | u16 payload size | 54 |
| 4, 6 | Two u16 fields | 1 and 11 in every sample |
| 8, 10 | i16 integer lines, X and Y | Truncate towards zero. A nonzero sub-line delta has the sign of the movement and magnitude 1. |
| 14, 18 | i32 fixed-point lines, X and Y | Signed 16.16. For point input, truncate `points × 65536 / 10` towards zero. |
| 26, 30 | i32 points, X and Y | Continuous point delta or ten times the discrete line delta |
| 52 | u16 flags | 0 for line samples, 2 for continuous point samples |
| 54, 56 | u16 pointer position, X and Y | Render/backing pixels |

The remaining bytes (12–13, 22–25 and 34–51) were zero in every sample. The client preserves them as zero. Positive Quartz X (axis 2) scrolls a page left, so a positive Windows horizontal delta is negated. Positive vertical deltas scroll up on both systems. Only the pointer position is scaled from logical to backing coordinates. At Retina 2×, the location doubles on each axis and the scroll distance keeps its units.

During an established left-button selection drag, even a discrete notch sends one continuous event with the equivalent point distance. The same write refreshes the held pointer at the current position, an adjacent position and the original position. In Chrome, a discrete three-line scroll animated past this refresh and left the selection endpoint on line 22 with the pointer over line 27. With the continuous event, six alternating three-line inputs kept the anchor on line 21 and the endpoint on the line under the pointer on every step (23, 22, repeated three times). The selection survived release.

## Application measurements

The native message was replayed to the same Mac. A Quartz event tap and isolated Chrome and Terminal.app fixtures measured the server event and how each application consumed it. The Terminal fixture enabled SGR mouse reporting.

| Input encoded in `0x17` | Quartz or application result |
|---|---|
| +3 or −3 vertical lines | One Quartz event per input, with integer line delta ±3 and point delta ±30. Chrome scrolled 120 CSS pixels in the requested direction. Terminal.app delivered three vertical wheel reports in that direction. |
| +19 or −19 horizontal points | Chrome scrolled 19 CSS pixels along the horizontal axis, left for positive Quartz X and right for negative X. The TUI received no vertical wheel reports from horizontal movement. |
| +11 horizontal and −7 vertical points in the same event | The Chrome page moved −11 CSS pixels in X and +7 in Y. |

## Standard RFB pointer masks

On macOS 27.2.1, a loopback OrchardScreen session sent one RFB `PointerEvent` press and release per mask. A Quartz event tap intercepted the events before delivery to applications. The desktop had 1706 × 1066 logical points and 3412 × 2132 backing pixels. The table uses Quartz axis order (vertical, horizontal).

| RFB mask | Quartz event | Continuous | Point delta | Integer line delta | Fixed-point line delta |
|---|---|---|---|---|---|
| `0x08` | One scroll wheel | Yes | (+1, 0) | (+1, 0) | (+0.1, 0) |
| `0x10` | One scroll wheel | Yes | (−1, 0) | (−1, 0) | (−0.1, 0) |
| `0x20` | Other mouse down and up, button 5 | — | — | — | — |
| `0x40` | Other mouse down and up, button 6 | — | — | — | — |

The original viewer expanded a Windows wheel delta of 120 at the default three-line setting to 100 presses. Ten isolated single-event samples from the Windows viewer each produced 100 steps. An application that counts wheel events therefore sees 100 inputs for one notch. In a separate headless Chromium 158 test, one 100-pixel input and 100 one-pixel inputs both moved a page 100 CSS pixels. The page received one and 100 wheel events respectively.

Holding Shift during a second loopback run set the Shift flag on both vertical events. Their point and line deltas stayed on axis 1. Converting equivalent synthetic Quartz events to AppKit events gave `scrollingDeltaX,Y = (0, 1)` for the precise one-pixel Shift event and `(1, 0)` for a discrete one-line Shift event. The RFB pulses produced the precise form.

## Checking physical input on Windows

On the test PC, `SPI_GETWHEELSCROLLLINES` and `SPI_GETWHEELSCROLLCHARS` both returned 3. Historical viewer samples classified the wheel events as Mouse and did not record the axis. A probe for the running viewer stopped before injecting a horizontal wheel event because the previous foreground window could not be reliably restored. Delivery of a physical horizontal swipe or tilt-wheel event to `PointerWheelChanged`, and receipt of `WM_MOUSEHWHEEL` by the top-level subclass, remain unverified on this PC.

To check a physical swipe, set `PerfLog` to `true` in `%LOCALAPPDATA%\OrchardScreen\settings.json` before connecting. Swipe in one horizontal direction over the picture and note the time. In `%LOCALAPPDATA%\OrchardScreen\perf.log`, `mHEvt` and `mHDelta` report the horizontal event count and signed delta for WinUI's Mouse category. `tpHEvt` and `tpHDelta` cover the Touchpad category. `mStep` and `tpStep` count native scroll events written for the corresponding category, across both axes. Check both categories. Opposite directions in one second can cancel in the delta column while the count still records both events.
