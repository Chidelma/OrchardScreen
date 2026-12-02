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

The field-9 table contains `60000000` and `20000000`, the logged `TXMaxBitrate` and `TXMinBitrate` (*inferred*: a bitrate tier table). The video answer’s field 5.1 matched the lowest incoming video SSRC on both sides of a resize. Audio field 3.1 is an inferred SSRC.

Video description (field 5):

| Field | Offer | Answer |
|---|---|---|
| 1 | u32 (*inferred* SSRC) | u32 |
| 2 | 0 | 0 |
| 3 (repeated) | payload entries, below | the same two payload types, 100 first |
| 4, 5 | absent | 3840, 2160 (negotiated canvas for this offer, verified by the resize runs below) |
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

## Dynamic resolution

Live tests on 2026-12-01 used the CLI on macOS 27.2.1 (26B131), bound to loopback and connected to the same Mac’s LAN address. Each session began at 1920×1080. The dimensions in the request are render pixels / logical points. FFmpeg decoded each generation separately.

| Resize request | Descriptor +0x96 | Re-offer | Returned `0x451` logical / backing | Decoded YUV 4:4:4 strip |
|---|---:|---|---|---|
| 3144×1792 / 1572×896 | 0 | Fresh identity and keys | 1572×896 / 3144×1792 | 3144×448, 1035 pictures |
| 3840×2160 / 1920×1080 | 7 | Original offer and keys | 1920×1080 / 3840×2160 | 3840×544, 797 pictures |
| 4608×2592 / 2304×1296 | 0 | Fresh identity and keys | 960×540 / 1920×1080 | 1920×272, 994 pictures |

1. The client advertises both `0x44d` and `0x451`. With only `0x451`, the Mac applied the mode but omitted the layout. In the framebuffer-only probe, adding `0x44d` to the same encoding list yielded both layouts and 73 painted updates on the complete new 3144×1792 framebuffer. In a separate live session, stopping HEVC after the first four strips produced a full RFB frame 674 ms later. A subsequent Retina resize on that TCP connection produced two complete 3144×1792 framebuffer updates without another media offer.
2. The 196-byte dynamic `0x1d` contains one mode, flag bit 0 set, display type 4, and current and preferred indices both 0. The descriptor maximum was 3840×2160 for the first two requests and 4608×2592 for the over-limit request. The agent logged the requested pixel and point sizes, dynamic geometry enabled, and the value at +0x96 as `rotations`. Both 0 and 7 accepted unrotated Retina modes. OrchardScreen sends 0.
3. The server sent a new layout and a type 1 media announcement. The client rearmed cursor updates with `0x09` and a full `0x03`, then sent one `0x1c`. The second type 2 answer carried the new four-strip group’s base SSRC. Its video fields 4/5 changed from 1920×1080 to 3144×1792 or 3840×2160. They describe the negotiated video canvas. The window planner therefore retains its 3840×2160 default ceiling. The server's actual fallback geometry comes from the layout.
4. Even an explicit `0x1d` requesting the current size restarted the server’s streams. The client re-offers when that request is acknowledged. Unsolicited same-size layout notifications only rearm cursor updates.
5. A fresh session ID, two new CallIDs and four new keys worked, as did resending the original offer byte for byte. Both returned a new base SSRC, four consecutive video SSRCs, fresh parameter sets and a base-strip IRAP. Production rotates identities and keys so delayed packets from the previous round cannot authenticate. The tests establish interoperability for both strategies on this host.

On a Windows-to-Mac resize, the Windows video socket reported Winsock 10054 on `ReceiveFrom` 143 ms after sending `0x1d`, before the new layout arrived. A Windows loopback test reproduced the error by sending an RTCP acknowledgement to a peer that had just closed its UDP port. The viewer keeps that socket open during the display change so it can receive the new HEVC stream. The pre-layout allowance expires after the same ten seconds used for a media answer. Established streams retain their existing failure handling.

Audio restarted in both runs. Even reusing the offer changed the audio SSRC, sequence origin and RTP timestamp origin. The measured gap between the last old packet and first new packet was 1.53 s with the original offer and 1.65–1.67 s with fresh keys. In a fresh-key repeat FFmpeg decoded all 107 old-source and 332 new-source access units as stereo AAC-ELD at 48 kHz, 480 samples per packet. No sequence or timestamp gaps occurred within those two segments. The Windows player starts a fresh AAC decoder for the new SSRC and keeps its output device open.

To reproduce, set `ORCHARDSCREEN_PASSWORD` in the process environment. With a free media session, run the following from the repository root, substituting the Mac’s LAN address and account.

```sh
dotnet run --project src/OrchardScreen.Cli -- <mac-lan-ip> --user <account> --local 127.0.0.1 \
  --probe-media 6 --resize 1572x896@2 --dump out/m4/retina
dotnet run --project src/OrchardScreen.Cli -- <mac-lan-ip> --user <account> --local 127.0.0.1 \
  --watch 5 --resize 1572x896@2
```

`--resize` dimensions are logical points. The `@2` suffix doubles each backing dimension. With `--dump`, the resize probe writes Annex B video per generation and AAC access units per SSRC, each preceded by its little-endian 16-bit byte length. `--reuse-offer` and `--rotations 7` reproduce the other descriptor and key choices. The probes send no keyboard or pointer events. No cursor change occurred after the resize during the passive framebuffer run. An encrypted-session test covers selecting a cached cursor after the resize and checks the rearm messages.

## System audio

In a live session on 2026-11-30 the Mac sent one raw AAC-ELD access unit per authenticated PT 101 packet. Over 100 packets the RTP timestamp advanced by 480 samples at each step. The Mac logged 48 kHz and 480 samples per frame with SBR disabled. FFmpeg decoded the payloads as stereo with AudioSpecificConfig `F8 E6 50 00`, producing 48,000 PCM frames in one second. Distinct tones on the left and right channels verified the layout.

Windows plays this format through the default multimedia endpoint using shared-mode WASAPI. Audio has its own reorder buffer, decoder and playback queue. A video keyframe request leaves audio running. A process-loopback measurement of the released viewer detected the Mac’s 660, 990 and 770 Hz tones in order on both repetitions.

The playback queue preserves packet order during ordinary jitter and adds no start threshold. When a device read finds more than two 10 ms packets beyond the requested frames, it skips older audio and leaves one packet queued after the read. A 2 ms crossfade smooths the cut. When a read finds the queue empty, it conceals the underrun: it plays the last 10 ms of real audio backwards while fading it out over those 10 ms, then plays silence. Mirroring the newest frame keeps the waveform continuous where real audio stops. Audio that arrives afterwards crossfades in from the concealment over 2 ms. The first audio of a stream fades in the same way.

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
