# Media negotiation (High Performance mode)

Observed on 2026-11-29 on one Mac (macOS 26, Apple silicon): the native Screen Sharing.app, in High Performance mode, connected to that same Mac through `orchardscreen-cli relay`, with the decrypted records and macOS's own logs read side by side. Section numbers (§) refer to the protocol document named in AGENTS.md. Field meanings marked *inferred* come from matching values against the configuration AVConference writes to the system log; the rest are only values seen once.

## Sequence

| # | Direction | Message | Size seen |
|---|---|---|---|
| 1 | C→S | `SetEncodings` (encrypted) starting `0x3f2, 0x3f3, 0x3ea, 6, 16, …` | 14 encodings |
| 2 | S→C | FramebufferUpdate rectangle, encoding `0x3f2`, announcement (type 1) | 36-byte payload |
| 3 | C→S | `MediaStreamOptions` (`0x1c`) offer | 1216–1217 bytes |
| 4 | S→C | FramebufferUpdate rectangle, encoding `0x3f2`, answer (type 2) | 792-byte payload |
| 5 | | UDP media starts: audio on server port 5900, video on 5901 (§10.4) | |

In Standard mode the client advertises the same list without `0x3f2`, and none of the above happens.

After the answer the native client sends no further `FramebufferUpdateRequest`. The Mac still sends `0x450` cursor rectangles and `0x14` status messages unasked. The client's steady `0x10` messages during that time are its encrypted input events (§8.2).

## `0x3f2` rectangles

Both are single-rectangle FramebufferUpdates with `x = y = w = h = 0` and encoding `0x3f2`, followed by `u16 payload_len || payload`.

Announcement (type 1), payload as seen:

```text
0001 0001 00000000  170c 00000001  170d 00000001  0000 00000000  00…00 (10 bytes)
```

Read as `u16 version = 1 || u16 type = 1 || u32 flags || {u16 udp_port || u32 stream_flags} × 3 (audio, video1, video2) || zero padding`. The split is *inferred* from the client's log line `flags 0  audio UDP 5900, audio1 flags 1  video1 UDP 5901 … video2 UDP 0`.

Answer (type 2), payload header:

| Offset | Field | Seen |
|---|---|---|
| +0x00 | u16 version | 2 |
| +0x02 | u16 type | 2 |
| +0x04 | u32 flags | 1 |
| +0x08 | u16 audio_answer_len | 312 |
| +0x0a | u16 video1_answer_len | 462 |
| +0x0c | u16 video2_answer_len | 0 |
| +0x0e | u32 reserved | 0 |
| +0x12 | audio answer, then video1 answer | |

The answer carries no SRTP key blobs.

While a viewer on another machine held a media session, a second client advertising `0x3f2` got a 16-byte type-1 payload with version 3 and no ports, `0003 0001 00000000 0000 0001 0000 0001`, seen once (*inferred*: the media path is taken).

## `0x1c` offer

The top-level layout in §10.3 holds, with two differences:

| | §10.3 says | Seen |
|---|---|---|
| +0x00 | `u16 message_type = 0x1c`, big endian | `1c 00`: u8 type, u8 padding, like other client messages. `+0x02` is the size of the rest (`len − 4`) |
| +0x06 flags | host order, bits in byte +0x06 (`07 00 00 00`) | `00 00 00 05` |

Seen values: `message_version = 3`, `audio_offer_len = 435`, `video1_offer_len = 561` or `562`, `video2_offer_len = 0`, reserved 0, and the whole message ends exactly after the video1 offer.

## Per-stream blobs (offer and answer)

Each audio, video1 or video2 blob in the offer and the answer is a binary property list (`bplist00`):

| Key | Offer | Answer | Value |
|---|---|---|---|
| `avcMediaStreamNegotiatorMediaBlob` | yes | yes | zlib stream (`78 da`) holding a protobuf |
| `avcMediaStreamNegotiatorMode` | yes | no | integer: audio 8, video 7 |
| `avcMediaStreamOptionCallID` | yes | no | UUID string, different per stream |
| `avcMediaStreamOptionRemoteEndpointInfo` | yes | yes | 32-byte protobuf: `1: 0, 2: 1, 3: model identifier, 4: version string, 5: OS build` |

### MediaBlob protobuf

Field numbers as decoded without a schema.

| Field | Audio offer | Video offer | Audio answer | Video answer |
|---|---|---|---|---|
| 1, 2 | 1, 1 | 1, 1 | 1, 1 | 1, 1 |
| 3 | `{1: u32, 2: 0, 3: 0, 4: 7807, 5: 0, 6: 0}` | absent | `{1: u32, 2: 0, 3: 0, 4: 5632, 5: 1536, 6: 1}` | `{1–5: 0, 6: 1}` |
| 5 | absent | video description, below | absent | video description, below |
| 6 | `"Viceroy 1.7.0"` | same | same | same |
| 8 | 0 | 0 | 0 | 0 |
| 9 (repeated ×10) | `{1, 2, 3}` entries, e.g. `{0, 60000000, 262144}`, `{1, 299}`, `{16, 4100}` | the same ten, other order | the same ten | the same ten |
| 12 | absent | absent | `{1: 4, 4: 4}` | absent |
| 13 | large u64 | large u64 | absent | absent |
| 14, 16 | 2, 0 | 2, 0 | 2, 0 | 2, 0 |
| 18 | 1 | 1 | absent | absent |

The field-9 table contains `60000000` and `20000000`, the logged `TXMaxBitrate` and `TXMinBitrate` (*inferred*: a bitrate tier table). Audio field 3.1 and video field 5.1 look like SSRCs (*inferred*: same magnitude as the logged `LocalSSRC`, not compared byte-for-byte).

Video description (field 5):

| Field | Offer | Answer |
|---|---|---|
| 1 | u32 (*inferred* SSRC) | u32 |
| 2 | 0 | 0 |
| 3 (repeated) | payload entries, below | the same two payload types, 100 first |
| 4, 5 | absent | 3840, 2160 (*inferred*: maximum canvas, matching §10.9's cap) |
| 6 | 4 | 4 (*inferred*: tiles per frame; the log shows `TilesPerFrame = 4`) |
| 7, 8, 9, 12 | 1, 255, 1, 1 | same |

Payload entry (field 5.3): `{1: payload_type, 2: repeated {1, 2, 3, 4: 0}, 3: feature string, 4: n}`. In the offer the repeated entries are `{1, 1, 50115}`, `{1, 2, 50115}` (twice each for 123, once each for 100); in the answer `{1, 1, 128}`, `{1, 2, 128}` for both.

| payload_type | Feature string (offer) | n |
|---|---|---|
| 123 | `FLS;MS:-1;LF:-1;LTR;CABAC;POS:0;EOD:1;HTS:2;RR:3;SW:4;AR:16/9,5/8;XR:16/9,5/8;` | 1 |
| 100 | `FLS;LF:-1;POS:5;EOD:1;HTS:2;RR:3;POSE:4;SW:0;AR:16/9,5/8;XR:16/9,5/8;` | 14 |

Payload type 100 is HEVC (§10.4). In the answer its feature string, `XR:16/9,5/8;LF:-1;POSE:4;AR:16/9,5/8;HTS:2;SW:0;FLS;POS:5;EOD:1;RR:3`, is exactly the logged `RxCodecFeatureListString` of the negotiated video stream.

## Negotiated configuration in the system log

`log show --predicate 'process == "ScreensharingAgent"'` around the exchange prints AVConference's parsed result (`AVCVideoStream configure`, about 130 keys). Values from this session: codec HEVC, payload type 100, 1920×1080 at 60 fps, `TilesPerFrame = 4`, SRTP and SRTCP cipher suite 7, two 46-byte media keys per direction, RTCP on with a 1-second send interval and a 3-second timeout, bitrate 20–60 Mbit/s. Use it to check that a hand-built offer is parsed as intended.

## UDP addressing

The server sends media from its UDP ports 5900 and 5901, bound to the local address of the TCP connection, to the same port numbers at the client's TCP address. Neither side's ports appear in the offer or answer, and the server starts sending without receiving any UDP from the client. Its log shows this as `remoteAddress <private> port 5900` and `video stream remote port 5901`; the native client creates its UDP sockets only after the answer arrives.

On one Mac the client's ports collide with the server's unless the two TCP ends use different addresses. `127.0.0.1` → LAN address works. LAN address → Tailscale address times out at TCP connect.

## Own offer from the CLI

`orchardscreen-cli <host> --user <account> --probe-media <seconds> [--local <client address>] [--dump <prefix>]` enables media in the protocol session. The session advertises `0x3f2` first and binds the announced UDP ports on the TCP connection's local address. Use `--local` to choose that TCP address. The library generates four SRTP keys and sends a `0x1c` offer with a fresh session UUID and a separate CallID and SSRC for each stream. After the answer it authenticates and decrypts video with the video stream's `key2`. A separate receiver uses the audio stream's `key2` and delivers PT 101 payloads to the viewer. The probe reports receive statistics and picture and byte counts per strip. With `--dump`, it writes decrypted video RTP to `<prefix>.rtp` and complete strip pictures in Annex B decoding order to `<prefix>.h265`.

Result on 2026-11-29 (host `192.168.1.7`, `--local 127.0.0.1`, 5 seconds):

| Port | Packets | Authenticated |
|---|---|---|
| 5900 | RTP PT 101, one SSRC, 496; RTCP SR (PT 200), 4 | all |
| 5901 | RTP PT 100 on four consecutive SSRCs (`…12` to `…15`), 7964; RTCP SR, 4 | all |

So the server accepts the offer without `ViewerInfo`, `0x3f3` or `0x3ea`, and `key2` is the server-to-viewer key for both streams. The first decrypted video packet is an aggregation packet (`60 01`, DONL, then a VPS), followed by fragmentation units of type 20 (IDR), as §10.6 describes. The Mac's built-in speaker is muted from the answer until the session closes.

## System audio

In a live session on 2026-11-30 the Mac sent one raw AAC-ELD access unit per authenticated PT 101 packet. Over 100 packets the RTP timestamp advanced by 480 samples at each step. The Mac logged 48 kHz and 480 samples per frame with SBR disabled. FFmpeg decoded the payloads as stereo with AudioSpecificConfig `F8 E6 50 00`, producing 48,000 PCM frames in one second. Distinct tones on the left and right channels verified the layout.

Windows plays this format through the default multimedia endpoint using shared-mode WASAPI. Audio has its own reorder buffer, decoder and playback queue. A video keyframe request leaves audio running. A process-loopback measurement of the released viewer detected the Mac’s 660, 990 and 770 Hz tones in order on both repetitions.

The playback queue preserves packet order during ordinary jitter. When a device read finds more than two 10 ms packets beyond the requested frames, it skips older audio and leaves one packet queued after the read. A 2 ms crossfade smooths the cut.

If the audio UDP socket fails during an active session, the receiver can rebind the negotiated port and keep its SRTP replay window, packet order and decoder. Session metrics report receive errors, successful reopens and the last socket error code. In a Windows loopback test, interrupting the socket produced Winsock error 10004. The same decoder then received and decoded a further 20 authenticated packets on the original port.

During ten minutes of 1080p60 playback on Windows, all 121 timed tones reached the viewer’s process loopback. Relative to the first composited frame of each flash, the median audio lag was 95.5 ms (5th–95th percentile 87.5–100.2 ms). The session recorded one audio receive error (997) and one successful reopen. The subsequent markers continued in the same viewer session.

## Video stream

Observed in three sessions on 2026-11-29 (`--probe-media --dump`, 1920×1080 logical), decoded with FFmpeg's software HEVC decoder.

| Fact | Seen |
|---|---|
| Codec | HEVC Range Extensions, `yuv444p`, every picture 1920×272 |
| Tiles | Each SSRC carries one horizontal strip as its own picture. Strip position is SSRC minus the lowest SSRC, top first; the four strips cover 1088 rows, and the 8 rows below 1080 are padding |
| Parameter sets | Each SSRC starts with an aggregation packet holding VPS, SPS and PPS; all four sets are byte-identical |
| References | Only the lowest SSRC sends an IDR (type 20), once, at the start. Every other picture is type 1 and may reference pictures of other strips |
| DON | Numbers pictures, not NAL units: an aggregation packet of parameter sets and the slice after it share one DON. DONs run consecutively across the four SSRCs in decoding order |
| POC | Rises by 1 per picture in DON order, so output order equals decoding order |
| Frames | Pictures of one frame share an RTP timestamp (597 timestamps in 10 seconds, in steps of 400: 60 frames per second on a clock of about 24 kHz, *inferred*) and the last packet of each picture has the marker bit. A frame carries pictures only for strips that changed |

Fed to one decoder in DON order, a 10-second capture of 2374 pictures decoded with no errors.

## Capturing a session with the relay

`orchardscreen-cli relay` accepts Screen Sharing.app as a type-33 server with its own RSA key, signs in to this Mac's screensharingd with the same account, and writes every decrypted record to a JSON Lines file. Both addresses must belong to this Mac. Authentication packets are logged by length only, and the SRTP key blobs of a `0x1c` offer are zeroed in the capture.

```sh
ORCHARDSCREEN_PASSWORD="…" orchardscreen-cli relay --listen <this Mac's Tailscale IP>:5997 \
  --upstream <same IP>:5900 --user <account> --capture out/relay.jsonl
```

Screen Sharing.app behaviour that decides whether a capture works:

| Behaviour | Consequence |
|---|---|
| A connection to `127.0.0.1` is treated as an SSH tunnel (`ssh tunnel does not support pro mode`) | Listen on a non-loopback address of the Mac |
| Offered only security type 33, it closes the session and reports that it cannot connect to its own computer | The relay offers the Mac's list `30, 33, 36, 35` and accepts only 33 |
| It caches the server's RSA key per address and port, then skips the key request | The relay keeps its key in `relay-rsa.pem` next to the capture. After the key changes, use a new port |
| `open vnc://…` connects in Standard mode | Choose High Performance for the connection inside the app |
| Addresses typed in the app's address window are sometimes rejected as local before any connection | Open the address with `open vnc://…` first, then switch that connection to High Performance |
