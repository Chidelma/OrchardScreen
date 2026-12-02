# Connection metrics

When scrolling becomes blurry, note the time. Find the matching UTC sample and check `path` and `media.state`. A rise in `video.totals.completedRecoveries` while the path stays `hevc` means the viewer rebuilt the visible canvas on the same connection. A switch to `rfb` with `media.endReason` `RecoveryTimeout` means the full refresh missed its deadline. While HEVC stays active, compare `video.interval.mbps` with the rate reported to the Mac (`video.link.reportedRateKbps`), the age of that estimate, and the time taken to decode and present the strips.

## Recording and reading

The launcher setting **Save connection metrics** (under Settings, off by default) applies to the next connection. While it is on, the Windows viewer writes JSON Lines to `%LOCALAPPDATA%\OrchardScreen\metrics\`: one sample per second, and a final sample after the connection's audio, video and input have stopped. The final sample's connection fields (`tcpRttMs`, `display`, `media`, `video.totals`, `video.link` and the audio receive counters) hold their values from the moment the viewer disconnected, so closing the connection does not add drops or a `Disposed` end reason. Files hold numeric measurements, timing, display dimensions, connection states, the app version, OS, GPU name and a random session ID. They never hold host names, user names, screen contents or clipboard data. All processing is local.

A session's file is split into 4 MiB segments named `session-<UTC>-<session ID>-<sequence>.jsonl`. Starting a segment deletes the oldest closed segments until the directory fits in 64 MiB. Several viewers can record at once.

| Reader | How |
|---|---|
| Bug reporter | **Copy last session summary** under the setting copies the text summary of the most recent session |
| Developer | `dotnet run --project src/OrchardScreen.Cli -- metrics [directory \| file.jsonl] [--session <id-prefix>] [--last N] [--timeline]` |
| Live view | `Get-Content (Get-ChildItem "$env:LOCALAPPDATA\OrchardScreen\metrics\session-*.jsonl" \| Sort-Object Name -Descending \| Select-Object -First 1).FullName -Wait -Tail 1` |

The summary combines a session's segments in sequence order and reads its totals from the last sample. A session without a final sample is marked incomplete. If rotation deleted its first segments, the summary says so. `--timeline` prints one row per sample. The highest HEVC presentation rate counts complete intervals only: 30 presentations with new strips over a 1,250 ms interval give 24 frames/s.

## File format

Each line is one JSON object with a `kind`. Missing observations have no field, and a section with no observation is left out. Durations, rates and sizes in milliseconds and Mbit/s are rounded to three decimals.

| `kind` | When | Fields |
|---|---|---|
| `meta` | First line of every segment, and again when the GPU name becomes known | `schema` (2), `sessionId`, `utc`, `appVersion`, `buildId` (the executable's module version ID, which changes when the code changes), `os`, `gpuAdapter` |
| `sample` | Every second, and once more on disconnect with `final: true` | The fields below |

Fields under `interval` describe only the sample's interval. Fields under `totals` are cumulative for the session. The rest are values at sample time.

### Session

| Field | Measurement |
|---|---|
| `utc`, `elapsedMs`, `intervalMs`, `final` | End of the sample in UTC; elapsed time and interval length on the viewer's monotonic clock; present only on the final sample. |
| `path` | Path of the last frame submitted to the swap chain: `hevc`, `rfb`, or `none` before any frame. A static desktop keeps its last path. |
| `tcpRttMs` | Windows' smoothed round-trip estimate for the RFB TCP socket. It can keep an earlier estimate while idle. [TCP_INFO_v0](https://learn.microsoft.com/en-us/windows/win32/api/mstcpip/ns-mstcpip-tcp_info_v0) |
| `display.backing` | Framebuffer size in pixels. Compare similar sizes when assessing a build change. |
| `display.input` | Mac desktop bounds in logical points. After a display layout arrives, pointer and wheel events are scaled from these bounds to the backing pixels. |
| `display.hevcCanvas` | Pixel size of the last complete HEVC canvas presented. Its width comes from the decoded strips and its height excludes their padding. It keeps this value after fallback to RFB. |
| `media.state`, `media.endReason` | Media negotiation state, and the first terminal reason. |

### Video

| Field | Measurement |
|---|---|
| `decoder.backend`, `decoder.fallbackReason` | Decoder last selected by the HEVC worker, `nvdec` or `software`, and the CUDA initialization, decode or upload error that selected software. It stays after RFB fallback. |
| `interval.mbps` | Incoming SRTP bitrate on the video port. |
| `interval.decodedStrips`, `interval.decodeP95Ms` | Strips decoded, and P95 from reading a strip's closing packet until FFmpeg returns its picture. With NVDEC the sample ends at the CUDA frame handoff. |
| `interval.presentedStrips`, `interval.presentP95Ms` | Strips submitted to Present, and P95 from reading the closing packet until submission, including the CUDA–D3D11 upload. Strips superseded before presentation count only toward decoding. Display scanout and Mac-side capture and encoding are not measured. |
| `interval.presentedFrames` | Swap-chain presentations containing at least one newly uploaded strip. Strips submitted together count as one frame. Redrawing for a pan or zoom without a new strip, or a static canvas, gives zero. Divide by `intervalMs / 1000` for frames/s. Absent in intervals that ended on another path with no new HEVC presentation. |
| `totals.rtpBytes`, `totals.receivedPackets`, `totals.expectedPackets`, `totals.missingPackets`, `totals.reorderedPackets` | Accepted SRTP datagram bytes including RTP headers and authentication tags, excluding IP, UDP and SRTCP; unique accepted packets; the sequence span per RTP source summed across sources; outstanding gaps, which fall when late packets arrive; packets accepted after a higher sequence number. Only gaps between observed sequence numbers are detectable. |
| `totals.rtcpReceived`, `totals.rtcpSent`, `totals.pictureAcksSent`, `totals.authFailures` | Control datagrams received and sent, successful picture ACKs, and authentication failures on the video port. |
| `totals.queueOverflows` | Failed writes to the 64-strip decode queue. A rise followed by a completed recovery means HEVC resumed on the same media session. |
| `totals.recoveryAttempts`, `totals.refreshRequestsSent`, `totals.completedRecoveries` | Decoder-reference restarts, FIR requests sent, and refreshes with all visible strips ready to present. The three-second recovery deadline includes waiting for the replacement canvas. A late base-strip fragment can fill a gap after an early FIR; then only the FIR count rises. |
| `link.maxJitterMs` | Largest RTP interarrival jitter estimate across sources, on the video stream's 24 kHz clock. |
| `link.reportedRateKbps`, `link.reportedQueueMs`, `link.rateSampleAgeMs` | Bandwidth and queue delay in the last rate-control report sent to the Mac, and the age of its bandwidth sample. The estimate can stay unchanged while incoming traffic changes. |
| `link.lastPacketAgeMs` | Time since the last accepted RTP packet. |

### Audio

Audio fields locate delay and loss by stage on Windows. They do not add up to one packet's latency. Mac-side capture and encoding, the driver and the hardware are not measured.

| Field | Measurement |
|---|---|
| `device.lowLatency`, `device.lowLatencyUnavailableReason` | Whether the IAudioClient3 low-latency path is active, and why it is not. Low latency needs a stream that the engine can mix without resampling; otherwise the output opens in standard shared mode. |
| `device.streamLatencyMs` | With low latency, the engine period granted, in whole milliseconds. In standard shared mode, the stream latency WASAPI reports, or the 20 ms requested when it reports none. Neither is the end-to-end output delay. The `device` fields stay after the output closes. |
| `device.endpointMs` | Audio handed to Windows but not yet rendered. When the padding cannot be read, NAudio returns the stream's average latency. |
| `interval.reorderWaitP95Ms`, `interval.packetToQueueP95Ms` | P95 from receiving a packet until it is published to the decoder queue, covering decryption and any wait for a missing packet; and until its PCM enters the playback queue, adding the decoder queue and decoding. Packets dropped from the queue are not sampled. |
| `interval.bufferedP50Ms`, `interval.bufferedP95Ms` | Playback queue depth whenever the device asks for audio, before any catch-up cut. It describes the queue, not one packet's wait. |
| `totals.gapPackets`, `totals.latePackets` | Sequence numbers skipped after the reorder buffer waited 10 ms or after they fell outside the 64-packet replay window; and authenticated packets that arrived after playback passed them, including a new source's first packets out of order. SRTP rejects a packet more than 64 sequence numbers late before it is counted. Many late packets mean the wait is short for the link's jitter. |
| `totals.queueDrops`, `totals.decodeFailures`, `totals.overflowMs` | Packets discarded because the eight-packet decoder queue was full, payloads the AAC-ELD decoder rejected, and decoded audio overwritten in the 100 ms playback ring before the device read it. |
| `totals.underruns`, `totals.concealedMs` | Times the device found the playback queue empty, and audio produced to cover the gaps, including silence after a concealment fades out. Underruns without gaps or drops point to packet timing rather than loss. |
| `totals.catchUpCuts`, `totals.cutMs` | Times playback skipped a backlog of more than two packets, and the audio skipped. A burst of delayed packets after an underrun produces a cut. |
| `totals.receiveErrors`, `totals.socketReopens`, `totals.lastSocketError` | Audio socket receive errors, successful rebinds of the negotiated port, and the last Winsock error code. See [media negotiation](media-negotiation.md). |

### RFB and input

| Field | Measurement |
|---|---|
| `rfb.paintedUpdates`, `rfb.bytes`, `rfb.mbps`, `rfb.requestToFirstByteP95Ms` | Framebuffer updates that painted or copied pixels in the interval, their decrypted bytes and bitrate, and P95 from request to first record, which includes waiting for the Mac to produce an update. The section is absent when nothing was painted. |
| `input.wheel.mouse`, `input.wheel.touchpad` | Per WinUI pointer category, while the viewer has control: wheel events, horizontal events, the sum of horizontal deltas, and native scroll steps produced. Opposite directions within one interval can cancel in the delta while the count keeps both. |

Screen fidelity and input-to-photon latency need a separate visual experiment.
