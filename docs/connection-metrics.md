# Connection metrics

When scrolling becomes blurry, note the time. Find the matching UTC sample and check `path` and `mediaState`. A rise in `completedRecoveries` while the path stays `hevc` means the viewer rebuilt the visible canvas on the same connection. A switch to `rfb` with `mediaEndReason=RecoveryTimeout` means the full refresh missed its deadline. While HEVC stays active, compare incoming bitrate with the rate reported to the Mac, the age of that estimate, and the time taken to decode and present the strips.

## Reading a session

The Windows viewer records one JSON line per second and a final partial interval on detach. Files live under `%LOCALAPPDATA%\OrchardScreen\metrics\`. The launcher setting **Save connection metrics** (under Settings) takes effect on the next connection and defaults to on. Files contain numeric measurements, timing, display dimensions, connection states, a viewer build ID and a random session ID. All processing is local.

```powershell
orchardscreen-cli metrics
orchardscreen-cli metrics C:\captures\metrics
Get-Content (Get-ChildItem "$env:LOCALAPPDATA\OrchardScreen\metrics\session-*.jsonl" |
  Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName -Wait -Tail 1
```

The report combines segments by session ID. Its TCP RTT percentiles describe the retained socket samples. The slowest HEVC and RFB intervals are identified by UTC and their within-interval P95. A new file starts at 4 MiB. Rotation prunes old, closed segments toward a 64 MiB directory budget. Multiple viewers can record concurrently.

For example, 30 HEVC presentations containing new strips over a 1,250 ms interval yield 24 frames/s. The CLI reports the highest rate across complete timer intervals and excludes the partial interval at detach. A session shorter than one timer interval can still record presentations in its final JSON row.

## Interpreting the fields

| Fields | Measurement |
|---|---|
| `utc`, `elapsedMs`, `intervalMs`, `final` | End of sample in UTC, elapsed and interval durations on the viewer's monotonic clock, and the final sample flag. |
| `buildId`, `backingWidth`, `backingHeight` | Viewer assembly build ID and framebuffer size in pixels at sample time. Compare similar sizes when assessing a build change. |
| `inputWidth`, `inputHeight` | Mac desktop bounds in logical points. After a display layout arrives, the session scales each axis from these bounds to the reported backing pixels when sending pointer and wheel events. |
| `lastHevcCanvasWidth`, `lastHevcCanvasHeight` | Pixel dimensions of the last complete HEVC canvas submitted successfully to Present. Its width comes from the decoded strips and its height excludes their padding. These fields first appear when an HEVC frame is presented and keep that observation after fallback to RFB. |
| `path`, `mediaState`, `mediaEndReason` | Path of the last frame submitted to the swap chain, negotiation state, and the first terminal media reason. `none` means no frame has been submitted. A static desktop keeps its last path. |
| `decoderBackend`, `decoderFallbackReason` | Last decoder selected by the HEVC worker, `nvdec` or `software`. The optional reason records the CUDA initialization, decode or upload error that selected software. The backend remains available after RFB fallback. |
| `videoOverflows` | Cumulative failed writes to the 64-strip decode queue. A rise followed by a completed recovery means HEVC resumed on the same media session. The three-second recovery deadline includes waiting for the replacement canvas. |
| `tcpRttMs` | Windows' smoothed round-trip estimate for this connection's RFB TCP socket. It can retain an earlier estimate while idle. [Windows TCP_INFO_v0](https://learn.microsoft.com/en-us/windows/win32/api/mstcpip/ns-mstcpip-tcp_info_v0) |
| `videoMbps`, `rtpBytes` | Measured incoming bitrate during the interval and cumulative accepted SRTP datagram bytes on the video port, including RTP headers and authentication tags. IP, UDP and SRTCP overhead are excluded. |
| `expectedPackets`, `receivedPackets`, `missingPackets`, `reorderedPackets` | Cumulative sequence span per RTP source, summed across sources, unique accepted packets, outstanding sequence gaps, and packets accepted after a higher sequence number. The gap count can fall when late packets arrive. A gap percentage uses the current gap count divided by the expected count when the latter is positive. |
| `maxJitterMs` | Largest RTP interarrival jitter estimate across measured sources, using the video stream's 24 kHz clock. |
| `reportedRateKbps`, `reportedQueueMs`, `rateSampleAgeMs` | Bandwidth and queue delay encoded in the last successfully sent rate-control report, and age of its underlying bandwidth sample. A receiver estimate can stay unchanged while actual incoming traffic changes. |
| `rtcpReceived`, `rtcpSent`, `pictureAcksSent`, `authFailures`, `lastVideoPacketAgeMs` | Cumulative control datagrams received and sent, successful picture ACK sends, video-port authentication failures, and time since the last accepted RTP packet. |
| `recoveryAttempts`, `refreshRequestsSent`, `completedRecoveries` | Cumulative decoder-reference restarts, FIR requests sent, and refreshes with all visible strips ready to present. A late base-strip fragment can fill a gap after an early FIR. In that case only the FIR counter increases. |
| `decodedStrips`, `presentedStrips`, `packetToDecodedP95Ms`, `packetToPresentP95Ms` | Counts and per-interval P95 from reading the strip’s closing packet until FFmpeg returns its picture or the renderer submits it to Present. With NVDEC the decode sample ends at the CUDA frame handoff. The presentation sample also includes the synchronized CUDA–D3D11 upload. Strips superseded before presentation contribute only to the decode timing. Physical display scanout and Mac-side capture/encoding are outside the measurement. |
| `hevcPresentedFrames` | Successful swap-chain presentations containing at least one newly uploaded strip within the HEVC canvas. Multiple strips submitted together count as one frame. The whole canvas counts when panned. A static canvas yields zero, including during viewport-only redraws. Divide by `intervalMs / 1000` for frames/s. The field is absent in older files and in intervals that ended on another path with no new HEVC presentation. |
| `audioGapPackets` | Cumulative sequence numbers that playback skipped after the reorder buffer waited 10 ms for them, or after they fell outside the 64-packet replay window. |
| `audioLatePackets` | Cumulative authenticated packets that arrived after playback had moved past their sequence number. They are usually skipped sequences that arrived after the wait, but a new source's first packets out of order also count. SRTP rejects a packet more than 64 sequence numbers late before it reaches this counter. Many late packets mean the wait is too short for the link's jitter. |
| `audioQueueDrops`, `audioDecodeFailures`, `audioOverflowMs` | Local losses: cumulative packets discarded because the eight-packet queue to the decoder was full, payloads the AAC-ELD decoder rejected, and decoded audio overwritten in the 100 ms playback ring before the device read it. |
| `audioUnderruns`, `audioConcealedMs` | Cumulative times the device found the playback queue empty, and audio produced to cover the gaps, including silence after a concealment fades out. Underruns without gaps or drops point to packet timing rather than loss. |
| `audioCatchUpCuts`, `audioCutMs` | Cumulative times playback skipped a backlog of more than two packets, and audio skipped. A burst of delayed packets after an underrun produces a cut. |
| `audioReorderWaitP95Ms`, `audioPacketToQueueP95Ms` | Per-interval P95 from receiving an audio packet until the receive thread publishes it to the decoder queue, and until its decoded PCM enters the playback queue. The first covers decryption and any wait for a missing packet. The second adds the decoder queue and decoding. Both are recorded when the packet reaches the decoder, so packets dropped from the queue are not sampled. |
| `audioBufferedMedianMs`, `audioBufferedP95Ms` | Depth of the playback queue when the device asks for audio, per interval, before any catch-up cut. It describes the queue, not how long a particular packet waited. |
| `audioEndpointMs`, `audioDeviceLatencyMs`, `audioLowLatency` | Audio handed to Windows but not yet rendered when the sample is taken, the stream latency WASAPI reports for the output, and whether the IAudioClient3 low-latency path is active. When the padding cannot be read, NAudio returns the stream's average latency instead. If WASAPI reports no stream latency, the 20 ms requested is shown. Driver and hardware output delay are not measured. |
| `rfbPaintedUpdates`, `rfbUpdateBytes`, `rfbUpdateMbps`, `rfbRequestToFirstByteP95Ms` | Per-interval count, decrypted message bytes, bitrate, and request-to-first-record P95 for framebuffer updates that painted or copied pixels. This delay includes waiting for the Mac to produce an update. |

Audio fields appear once the session receives audio. They locate delay and loss by stage on Windows. They don't add up to one packet's latency. Mac-side capture and encoding, the driver and the hardware are outside the measurement.

Missing observations have no JSON field. Zero bitrate in a measured stream can simply mean the screen stayed still. An RTP receiver can detect gaps only between observed sequence numbers. Screen fidelity and input-to-photon latency require a separate visual experiment.
