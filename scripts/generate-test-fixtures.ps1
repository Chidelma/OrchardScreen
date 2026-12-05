#!/usr/bin/env pwsh
param(
    [string]$Ffmpeg = 'ffmpeg.exe',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$data = Join-Path $PSScriptRoot '../tests/OrchardScreen.Windows.Tests/Data'
$colors = "geq=lum='if(eq(N,0),16,if(eq(N,1),235,if(eq(N,2),81,145)))':cb='if(lt(N,2),128,if(eq(N,2),90,54))':cr='if(lt(N,2),128,if(eq(N,2),240,34))'"
$gray = "geq=lum='64+N*40':cb=128:cr=128"

function Write-HevcFixture($name, $size, $planes, $crop) {
    $source = "nullsrc=s=${size}:r=1,format=yuv444p,$planes"
    $encoder = 'lossless=1:ctu=16:bframes=0:scenecut=0:info=0'
    if ($crop) { $encoder = 'qp=1:ctu=32:bframes=0:scenecut=0:info=0:log-level=error' }

    $arguments = @('-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', $source,
        '-frames:v', '4', '-pix_fmt', 'yuv444p', '-c:v', 'libx265', '-x265-params', $encoder)
    if ($crop) { $arguments += '-bsf:v', "hevc_metadata=$crop" }
    $arguments += '-f', 'hevc', '-y', (Join-Path $data $name)

    if ($DryRun) {
        $quoted = @($Ffmpeg) + $arguments | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }
        Write-Output ("& " + ($quoted -join ' '))
        return
    }
    & $Ffmpeg @arguments
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg exited with code $LASTEXITCODE generating $name" }
}

Write-HevcFixture 'strips444.h265' '64x16' $colors
Write-HevcFixture 'strips444-96x32.h265' '96x32' $gray
Write-HevcFixture 'strips444-crop64.h265' '192x160' $colors 'crop_right=128:crop_bottom=144'
Write-HevcFixture 'strips444-crop96.h265' '256x192' $gray 'crop_right=160:crop_bottom=160'

<#
macOS shell, from the repo root. tone.wav is 4 seconds of 48 kHz signed PCM16
stereo: 733 Hz left, 1151 Hz right, alternating tone levels (ASC F8 E6 50 00).
afconvert -f caff -d 'aace@48000#480' -s 2 -b 128000 tone.wav tone.caf
python3 - <<'PY'
import struct
from pathlib import Path

caf = Path('tone.caf').read_bytes()
pos = 8
chunks = {}
while pos < len(caf):
    kind, size = struct.unpack_from('>4sq', caf, pos)
    pos += 12
    end = len(caf) if size == -1 else pos + size
    chunks[kind] = caf[pos:end]
    pos = end

sizes = iter(chunks[b'pakt'][24:])
audio = chunks[b'data'][4:]
offset = 0
output = bytearray()
for index in range(22):
    size = 0
    for octet in sizes:
        size = (size << 7) | (octet & 127)
        if octet < 128:
            break
    else:
        raise ValueError('incomplete CAF packet table')
    packet = audio[offset:offset + size]
    if len(packet) != size:
        raise ValueError('truncated CAF audio')
    if index >= 2:
        output += struct.pack('<H', size) + packet
    offset += size
Path('tests/OrchardScreen.Windows.Tests/Data/eld-stereo.bin').write_bytes(output)
PY
#>
