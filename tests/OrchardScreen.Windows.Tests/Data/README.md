# HEVC strip fixture

Run in PowerShell from the repository root, with an FFmpeg build that includes libx265. Each 64×16 picture has constant Y, U and V samples. The filter sets plane values directly and x265 encodes them losslessly with one slice per picture and no B frames.

```powershell
$ffmpeg = 'ffmpeg.exe'  # any FFmpeg build with libx265 (a GPL build); only the fixture comes from it
$source = "nullsrc=s=64x16:r=1,format=yuv444p,geq=lum='if(eq(N,0),16,if(eq(N,1),235,if(eq(N,2),81,145)))':cb='if(lt(N,2),128,if(eq(N,2),90,54))':cr='if(lt(N,2),128,if(eq(N,2),240,34))'"
& $ffmpeg -hide_banner -loglevel error -f lavfi -i $source -frames:v 4 -pix_fmt yuv444p -c:v libx265 -x265-params 'lossless=1:ctu=16:bframes=0:scenecut=0:info=0' -f hevc -y tests/OrchardScreen.Windows.Tests/Data/strips444.h265
```

The resize test feeds a second stream with 96×32 strips, luma 64, 104, 144 and 184, and neutral chroma. Run the same command with the following filter and output filename `strips444-96x32.h265`.

```powershell
$source = "nullsrc=s=96x32:r=1,format=yuv444p,geq=lum='64+N*40':cb=128:cr=128"
```

The RTX 4060 driver accepts HEVC coded pictures from 144×144. The two NVDEC fixtures use the same four source colours and an SPS conformance window so the decoder still returns 64×16 and 96×32 visible strips. Use the matching source filter above with the coded size below, set `-x265-params 'qp=1:ctu=32:bframes=0:scenecut=0:info=0:log-level=error'`, and insert the listed bitstream filter before `-f hevc`.

| File | Coded size | Bitstream filter |
|---|---|---|
| `strips444-crop64.h265` | 192×160 | `-bsf:v hevc_metadata=crop_right=128:crop_bottom=144` |
| `strips444-crop96.h265` | 256×192 | `-bsf:v hevc_metadata=crop_right=160:crop_bottom=160` |

## AAC-ELD stereo fixture

`eld-stereo.bin` contains 20 raw access units from an offline synthetic stereo WAV. Its left channel carries a 733 Hz sine and its right channel a 1151 Hz sine. The WAV contains 4 seconds of 48 kHz signed PCM16 with alternating tone levels. Encode it with macOS AudioToolbox:

```sh
afconvert -f caff -d 'aace@48000#480' -s 2 -b 128000 tone.wav tone.caf
```

In the CAF packet table (`pakt`), skip the 24-byte header and read the variable-length packet sizes. In the audio data chunk (`data`), skip the four-byte edit count and split the remaining bytes at those sizes. Save zero-based packets 2 through 21, prefixing each unchanged packet with its size as a little-endian unsigned 16-bit integer. The resulting file exercises the 480-sample stereo configuration `F8 E6 50 00`.
