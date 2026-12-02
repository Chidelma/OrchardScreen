# Video pipeline

How HEVC video from the Mac reaches the viewer's screen. Stream facts are in [media-negotiation.md](media-negotiation.md).

## Example: one frame

The Mac changes the top half of a 1920×1080 screen.

1. UDP 5901 receives SRTP packets for strips 0 and 1 only; unchanged strips are not sent.
2. The receive thread authenticates and decrypts them (`SrtpReceiver`), rebuilds NAL units (`HevcDepacketizer`), orders them by DON (`DonOrder`), and closes each strip's access unit at its marker packet.
3. The decode thread feeds both access units, in order, to one HEVC decoder. Each yields one 1920×272 YUV 4:4:4 picture immediately. The viewer acknowledges each successfully decoded strip by its DON so the Mac can use it as a reference for later pictures.
4. The render thread copies each picture into a resident full-screen YUV canvas at `y = strip × 272`, clipped to 1080 rows. A pixel shader converts full-range BT.709 to RGB while drawing, and the frame is presented.

## Decoder measurements

FFmpeg 9.1 on the Windows test machine (i7-13700H, RTX 4060 Laptop with driver 591.44, no integrated GPU visible), decoding a 10-second capture of 2374 strips of 1920×272:

| Path | Result | Notes |
|---|---|---|
| Software, 1 thread | 3.1 s (1.3 ms per strip) | |
| Software, slice threads ×8 | 1.7 s (0.7 ms per strip, ≈3 ms per 1080p frame) | The stream uses WPP |
| Software, frame threads ×8 | 0.8 s | Higher throughput, but delays output by several pictures |
| NVDEC (`cuda`) | 0.7–1.0 s including setup, 0 errors | NVIDIA only. FFmpeg 8.1 and a 2024-02 build need one decoder thread; with more, `cuvidCreateDecoder` fails on 38 surfaces (limit 32) |
| Vulkan Video | 1.1–1.3 s including setup, 0 errors | |
| D3D11VA, D3D12VA | Not offered: `get_format` picks `yuv444p` | Re-check on FFmpeg upgrades |
| Media Foundation | Not tried | The built-in decoder does not cover 4:4:4 RExt |

The Mac keeps sending for at least 45 seconds without any RTCP from the viewer. A CLI probe on Windows over Tailscale received every packet with no firewall change, running as `dotnet.exe`.

## NVDEC decode and D3D11 upload

A 3840×2160 capture produced 797 pictures of 3840×544. On the RTX 4060 Laptop, sending each batch of four pictures from the CUDA decoder directly to the canvas reduced P95 decode-and-upload time from 35.40 ms with software decoding to 7.24 ms. The three paths produced identical hashes of the final Y, U and V canvas planes at both resolutions.

| Canvas | Strips | Decoder and upload | Wall time (s) | CPU time (s) | CPU (% of one core) | Four-strip batch P95 (ms) |
|---|---:|---|---:|---:|---:|---:|
| 1920×1080 | 2374 | Software, 8 slice threads + D3D11 upload | 5.410 | 1.641 | 29.3 | 15.29 |
| 1920×1080 | 2374 | NVDEC + host transfer + D3D11 upload | 4.266 | 0.461 | 8.5 | 9.79 |
| 1920×1080 | 2374 | NVDEC + CUDA–D3D11 copy | 1.700 | 0.125 | 7.5 | 4.39 |
| 3840×2160 | 797 | Software, 8 slice threads + D3D11 upload | 5.545 | 1.477 | 25.1 | 35.40 |
| 3840×2160 | 797 | NVDEC + host transfer + D3D11 upload | 4.822 | 0.555 | 10.9 | 31.51 |
| 3840×2160 | 797 | NVDEC + CUDA–D3D11 copy | 1.131 | 0.070 | 6.1 | 7.24 |

These are medians of four offline runs with rotating path order using the shipped FFmpeg build `n8.1.3-1004-g8524289d26`. Each run warmed the decoder, flushed it, then replayed the same in-memory access units in batches of up to four. Each path wrote three full-size R8 textures with the last strip clipped to the canvas. A D3D11 event query waited for each batch to finish. Interop mapped the planes once per batch and synchronized the CUDA stream before releasing its source frames. CPU time sums all process threads. CPU percentage is the median of each run’s CPU time divided by its wall time, with one fully occupied logical core at 100%. Setup, shader drawing, Present and network delivery were outside the timer.

| Visible strip | CUDA frame pool | Bytes per row on each plane |
|---|---|---:|
| 1920×272 | 1920×272 | 2048 |
| 3840×544 | 3840×544 | 4096 |
| 64×16 (cropped fixture) | 192×160 | 512 |
| 96×32 (cropped fixture) | 256×192 | 512 |

The decoded `AVFrame` has format `cuda` and its `AVHWFramesContext.sw_format` is `yuv444p` for 8-bit HEVC RExt. On the real captures the distance between adjacent plane addresses equalled pitch × pool height. The uploader uses FFmpeg's plane addresses, pitches and visible frame dimensions. One single-threaded codec context decoded 1080p → 4K → 1080p across flushes, producing all 2374, 797 and 2374 pictures without a decode error. The original tiny test pictures were below this GPU's 144×144 coded minimum. The hardware fixtures use an SPS conformance window to preserve the small visible canvases while changing the coded size. [NVIDIA NVDEC capabilities](https://docs.nvidia.com/video-technologies/video-codec-sdk/13.1/nvdec-video-decoder-api-prog-guide/index.html#nvdec-capabilities)

The Windows viewer prefers NVDEC with one decoder thread and low delay. For a media-enabled session it selects the DXGI adapter that CUDA associates with device zero. The test machine exposed three adapters named RTX 4060, two of which rejected registration. The canvas owns the registrations and an FFmpeg device reference until it releases the textures. It unmaps and synchronizes each copy before the decoder's output frames can be freed.

After reopening the live 3412×2132 Retina session with this build, the viewer presented the complete canvas with `decoderBackend=nvdec`. At 51 seconds the receiver had accepted 21,420 video packets with zero missing packets, authentication failures, queue overflows or recovery attempts.

A CUDA initialization failure selects the software decoder immediately. A runtime decode error switches the session to software, replays an independent base picture when available, or requests a new base IDR. On an interop error the renderer tries a host transfer for the current batch, requests a refresh and continues subsequent decoding with software. A graphics-device reset releases the canvas and its registrations and follows the viewer's existing RFB recovery path.

## Queue overflow and recovery

The receiver accepts 64 pending strip access units. If the next write fails, it counts one overflow, advances the decoder generation, drains the old queue and requests a base-strip IDR. The UDP publisher is the only writer. It drains synchronously before it can publish a new-generation unit. An old picture already taken by the decoder can finish, but its acknowledgement and canvas confirmation are generation-checked.

The viewer keeps the last complete canvas until every visible strip in the new generation has decoded. FIR requests are limited to one per second during an unfinished recovery. A second overflow while recovering can invalidate another generation, but the three-second deadline still runs from the first loss. Once the viewer confirms a complete canvas, a later independent overflow starts a fresh deadline. An unfinished recovery ends with `RecoveryTimeout` and RFB resumes on the same connection. The capture-only CLI confirms once it has consumed the new base IDR.

## Display scaling

In a live 4K session the Mac reported a 3840×2160-point virtual display at 60 Hz with a scale factor of 1. Windows presented a 3840×2160 HEVC canvas and the RFB framebuffer was 1920×1080. In Actual size, the video pixel at (1566, 694) maps to the Mac point (1566, 694). On a 1920×1080-point Retina desktop, the same pixel in a 4K canvas maps to (783, 347).

The viewer maps pointer and wheel positions within the drawn texture to Mac points. The protocol session converts those points to backing pixels for RFB `PointerEvent` (`0x05`) and [native scroll events](scroll-input.md) (`0x17`). On the 1532×904-point desktop with 3064×1808 backing pixels, a pointer at (1387, 531) points needs (2774, 1062) on the wire. Sending (1387, 531) on the wire placed the Mac pointer at (693, 265). In the same session, `ScreensharingAgent` logged a cursor position of (471, 293) and `screensharingd` recorded (942, 586). The conversion uses the initial requested geometry until the first `0x451`, then each confirmed layout. Each wheel batch uses one geometry snapshot, including the motion that refreshes a drag selection.

With **Match window** on, a 1572×896 DIP viewport at 200% requests 1572×896 points backed by 3144×1792 pixels. At 125% a 1280×800 DIP viewport requests 1600×1000 points and pixels. The threshold for 2× is 150%. The planner fits both dimensions proportionally within 3840×2160, rounds to even dimensions, and ignores minimized windows and viewports below 320×200 DIP.

On first layout, the viewer measures the remote view and adjusts the outer window to fit the desktop size already requested during sign-in. On a Windows display at 150%, a 2304×1327-pixel viewport matched the initial 1536×884-point Mac desktop. Later window or DPI changes settle for 275 ms before the viewer sends a resize. While a resize is in flight the viewer keeps the newest target, then evaluates it after the layout and media answer. When the Mac chooses a smaller size, an unchanged viewport keeps that answer.

During a resize, the last complete D3D11 canvas remains drawable. Each new compressed picture carries its generation and layout. The decoder flushes its references on the new IRAP and uses that generation’s backing dimensions to crop the padded bottom strip. The renderer uploads the complete first batch into a replacement canvas before switching textures. Pointer and wheel coordinates use the latest logical bounds and the viewport of the presented texture. If an offer times out, the same TCP connection withdraws media and requests a full RFB frame.

The Windows WARP test keeps a 64×60 canvas on screen while three of the four strips for a new 96×122 canvas decode. After the fourth strip arrives it checks every output pixel, including the bottom edge. The live Mac measurements and packet order are in [Media negotiation](media-negotiation.md#dynamic-resolution).

When a 3840×2160 desktop fits into a 960×540 window, one output pixel covers 16 source pixels. A one-pixel-wide white line across that area has 25% coverage. A WARP pixel test checks that its output stays at 64/255 at each of four positions. The old sampler returned black at the first position.

Offscreen D3D11 timings on the RTX 4060 Laptop GPU, in milliseconds per draw. Each cell is the median of seven groups of twelve draws with 4K textures already resident. The GPU timestamps cover drawing into the target. Decode, texture uploads, presentation and scanout are separate stages.

| Output | RGB before | RGB after | YUV before | YUV after |
|---|---:|---:|---:|---:|
| 960×540 | 0.120 | 0.107 | 0.019 | 0.042 |
| 1920×1080 | 0.178 | 0.174 | 0.086 | 0.051 |
| 3840×2160 | 0.175 | 0.173 | 0.130 | 0.127 |

Only the 960×540 case uses the additional samples. Its YUV drawing cost increased by 0.023 ms in this run.

## Comparing receiver builds

Use the same plaintext `.rtp` capture from `--probe-media --dump` for both builds. The CLI loads it once, warms up with one replay, and reports median elapsed time and managed allocations over seven more replays. Each replay assembles Annex B pictures in decoding order and hashes their bytes. Check the SHA-256, picture count and loss counters before comparing timings.

```sh
dotnet run -c Release --project src/OrchardScreen.Cli -- depacketize --measure out/long.rtp
```

On macOS arm64 with .NET 11, a 60,028-packet capture produced 9,667 pictures and 71,881,782 identical bytes before and after the fragment-storage change. With tiered compilation disabled for both builds, managed allocation fell from 343.0 MB to 77.3 MB. Across two processes per build, median replay time was 35.0–41.1 ms before and 28.3–30.7 ms after. These measurements cover depacketizing, ordering, assembly and hashing. The viewer's connection metrics cover packet-to-Present timing during a session.

## Decisions

| Area | Decision | Reason |
|---|---|---|
| Library | FFmpeg 8.1.4 built by `scripts/build-ffmpeg.sh` as `avcodec-62` and `avutil-60`, with the AAC and HEVC decoders and HEVC NVDEC. The DLLs ship under LGPL 2.1 or later with the build recipe and third-party notices, including statically linked winpthreads. The FFmpeg release carries the exact FFmpeg and nv-codec-headers sources | Covers software decoding and NVDEC (measured the same as 9.1, except NVDEC's one-thread limit). Building only what the viewer calls keeps the DLLs small |
| .NET binding | FFmpeg.AutoGen 8.0.x (MIT, latest release 2026-03, no 9.x yet); check `avcodec_version()` at load | Avoids hand-written struct offsets; pins FFmpeg to major version 8 |
| Preferred decoder | NVDEC, one decoder thread, CUDA–D3D11 upload | Lowest measured CPU time and completed-batch P95 at both resolutions |
| Software decoder | Up to eight slice threads, low delay | Starts on systems without usable CUDA and takes over after NVDEC or interop errors |
| Not now | Vulkan Video (needs Vulkan–D3D11 shared memory), D3D11VA via our own DXVA code (needs our own slice parsing), Media Foundation | Cost exceeds the gain until measurements say otherwise |
| Access units | Built from `NalUnit.Last` (the marker bit); no FFmpeg parser | A parser waits for the next picture to end the current one, which stalls a static screen |
| Canvas | Resident full-screen texture sized to the backing size from `0x451`, three `R8` planes in software, filled per strip and clipped | Unsent strips keep their last content; padding rows never reach the screen |
| Colour | Shader with full-range BT.709 (the SPS VUI), Y/U/V zero point 128/255 | Matches the stream; one draw pass |
| Scaling | Match the actual texture size to the drawn size. Use point sampling at 1:1 and linear sampling for ordinary resizing. For each axis reduced by more than 2:1, average two linear samples spaced half an output pixel apart | At an aligned 4:1 reduction, each source column or row contributes equally. The two-axis path samples four locations per plane. This preserves thin lines as their position changes during scrolling |
| Threads | The receive thread queues access units on a bounded channel. The decode thread publishes pictures to the render thread for upload and presentation. | The receive loop can drain the UDP socket while the decoder is busy. |
| Presentation | During continuous full-screen motion, publish the decoded strips with the same RTP timestamp together. If the next update covers only part of the screen, release it at the next timestamp or after one 60 Hz frame period. Subsequent partial updates publish immediately. | A scrolling desktop advances together across strips. A final change to a single strip still reaches the screen when the stream goes idle. |
| Video feedback | Send a receiver report every second and a separate rate-control report every 50 ms after video arrives. Send picture acknowledgements from the decode path. All three share the video SRTCP sender and port. | The Mac receives link measurements and learns which strip pictures the decoder can reference, including pictures superseded before presentation |
| Framebuffer requests | Stop while media is active; on fallback, request a full frame | Matches the native client; the Mac keeps pushing cursor shapes |
| First HEVC frame | Keep showing RFB until every visible strip has decoded. If the first canvas is incomplete five seconds after the answer, request a refresh when video packets have arrived, or return directly to RFB when none arrived | On a static desktop the last initial strip can be lost without a later packet revealing the gap |
| Reordered fragments | Deliver contiguous RTP immediately. Buffer a sequence gap for up to 10 ms per SSRC within the SRTP replay window. If the base strip’s final FU and RTP marker arrive while its picture still lacks a fragment, send a FIR during that window (at most once per second) | A late fragment can still complete the picture in the current decoder generation. A confirmed gap can reuse the FIR already sent for that picture |
| Lost reference | Keep the displayed canvas, request a base-strip IDR with an authenticated FIR on the video socket, and restart the shared decoding order. Acknowledge fresh decoded strips and publish the first replacement batch once all visible strips have decoded | Pictures may refer to other strips. Partial refreshes must stay off screen |
| Fallback | Return to the RFB framebuffer on the same TCP connection if a full refresh is still missing after three seconds, or on negotiation failure, unavailable software decoding or graphics-device loss | RFB remains available when video cannot deliver a complete picture |

From the two drafts behind this document, these were not adopted: D3D11VA as the main path (FFmpeg 9.1 does not offer it for this stream), and suppressing audio with a below-floor bitrate (the Mac mutes its speaker during a media session regardless).

## Order of work

| Step | Delivers | Verified by |
|---|---|---|
| 1 | `MediaSession` in the protocol library: offer built in code (no captured templates), UDP receive, SRTP, depacketizing, access units, stats | Unit tests; CLI live tests from the Mac and from Windows |
| 2 | `HevcDecoder` (software) and the YUV canvas and shader in `OrchardScreen.Windows` | `OrchardScreen.Windows.Tests` offline: a synthetic 4:4:4 strip stream decodes, composes and renders to expected pixels |
| 3 | Viewer integration, fallback to RFB, perf log fields (decode time, packet-to-present) | Live session from Windows; compare against the RFB path |
| 4 | NVDEC and CUDA–D3D11 upload with software fallback | RTX 4060 replay measurements, forced-backend pixel comparison, two-generation resize, hardware failure and resource-release tests |
| 5 | Window matching, Retina 2× and media re-offer after `0x451` | Mac CLI resize and oversize probes, Windows two-generation FFmpeg/D3D11 pixel test |

## Packet loss on the 4K viewer

A 3840×2160, 60 Hz scroll test dropped one middle RTP fragment of the base strip at each of three numbered frames. Windows desktop duplication read the same frame number at eight heights with no missed updates in the comparison windows. With a FIR at the end of the incomplete picture, desktop holds were 44.92, 47.90 and 41.16 ms. Waiting for the reorder deadline before sending the FIR gave 54.56, 61.03 and 55.92 ms at the same positions. Each early request restored one additional source frame. In a separate reorder trial the missing fragment arrived 1.18 ms late, just after the FIR. All 16 nearby frame IDs appeared, the decoder kept its references, and the Mac sent an extra IDR.

## Risks

| Risk | Plan |
|---|---|
| The server may omit a visible strip after a keyframe request | Track recovery attempts and completed canvases during live use. The three-second deadline includes waiting for visible strip coverage |
| The packaged `OrchardScreen.exe` may trigger a Windows firewall prompt for inbound UDP | Check at step 3 |
