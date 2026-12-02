#!/usr/bin/env bash
# Cross-compiles the minimal LGPL FFmpeg that OrchardScreen ships for Windows x64:
# avcodec and avutil only, with the AAC (including AAC-ELD) and HEVC decoders and HEVC NVDEC.
#
#   scripts/build-ffmpeg.sh <output-dir>
#
# Needs x86_64-w64-mingw32-gcc, nasm, make, pkg-config, curl and shasum (Ubuntu: mingw-w64 nasm make pkg-config;
# macOS: brew install mingw-w64 nasm pkgconf). The output holds the DLLs, the license texts, the configure line
# and the exact source archives, which a release publishes next to the DLLs.
set -euo pipefail

FFMPEG_VERSION=8.1.4
FFMPEG_SHA256=8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac
NVHEADERS_VERSION=13.0.19.1
NVHEADERS_SHA256=eab9d02d461035a4baded23d4f2e2834e5b17934820b79cea45baaf0c85383eb

for tool in x86_64-w64-mingw32-gcc nasm make pkg-config curl shasum; do
  command -v "$tool" >/dev/null || { echo "build-ffmpeg.sh needs $tool on PATH." >&2; exit 1; }
done

recipe_dir=$(cd "$(dirname "$0")" && pwd)
out=$(mkdir -p "${1:?usage: build-ffmpeg.sh <output-dir>}" && cd "$1" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fetch() { # url file sha256
  curl -fsSL --retry 3 -o "$out/$2" "$1"
  echo "$3  $out/$2" | shasum -a 256 -c - >/dev/null
}
ffmpeg_src=ffmpeg-$FFMPEG_VERSION.tar.xz
headers_src=nv-codec-headers-$NVHEADERS_VERSION.tar.gz
fetch "https://ffmpeg.org/releases/$ffmpeg_src" "$ffmpeg_src" "$FFMPEG_SHA256"
fetch "https://github.com/FFmpeg/nv-codec-headers/releases/download/n$NVHEADERS_VERSION/$headers_src" \
  "$headers_src" "$NVHEADERS_SHA256"

tar -xJf "$out/$ffmpeg_src" -C "$work"
tar -xzf "$out/$headers_src" -C "$work"
make -C "$work/nv-codec-headers-$NVHEADERS_VERSION" PREFIX="$work/prefix" install >/dev/null

configure=(
  --prefix="$work/install" --target-os=mingw32 --arch=x86_64 --cross-prefix=x86_64-w64-mingw32-
  --pkg-config=pkg-config --pkg-config-flags=--static
  --enable-shared --disable-static --disable-autodetect --disable-everything
  --disable-programs --disable-doc --disable-network
  --disable-avformat --disable-avdevice --disable-avfilter --disable-swscale --disable-swresample
  --enable-w32threads
  --enable-decoder=aac,hevc
  --enable-ffnvcodec --enable-cuda --enable-nvdec --enable-hwaccel=hevc_nvdec
  --extra-ldflags=-static # libgcc and winpthread go inside the DLLs; the UCRT stays a system DLL
)
(
  cd "$work/ffmpeg-$FFMPEG_VERSION"
  if ! PKG_CONFIG_PATH="$work/prefix/lib/pkgconfig" ./configure "${configure[@]}" >"$work/configure.out" 2>&1; then
    tail -n 20 "$work/configure.out" ffbuild/config.log >&2
    exit 1
  fi
  make -j"$(getconf _NPROCESSORS_ONLN)" >/dev/null
  make install >/dev/null
)

cp "$work/install/bin/avcodec-62.dll" "$work/install/bin/avutil-60.dll" "$out/"
x86_64-w64-mingw32-strip "$out/avcodec-62.dll" "$out/avutil-60.dll"
cp "$work/ffmpeg-$FFMPEG_VERSION/COPYING.LGPLv2.1" "$out/LICENSE.txt"
mkdir -p "$out/notices"
cp "$recipe_dir/build-ffmpeg.sh" "$out/"
cp "$recipe_dir/notices/"{sha2-BSD,winpthreads-COPYING}.txt "$out/notices/"

# Audited against the .o files and their .d dependencies in both built libraries.
# The source archives are hash-pinned, including the non-leading notices selected here.
notice() {
  printf '\n%s\n\n' "$1"
  sed -n "${2:-1,/\*\//p}" "$1"
}
(
  cd "$work/ffmpeg-$FFMPEG_VERSION"
  echo "This software is based in part on the work of the Independent JPEG Group."
  echo "The build uses the unmodified FFmpeg $FFMPEG_VERSION sources."
  for file in libavcodec/{faandct,jfdctfst,jfdctint_template,jrevdct}.c \
              libavutil/{adler32,avsscanf,fixed_dsp,sha,sha512}.c libavutil/{fixed_dsp,softfloat_tables}.h; do
    notice "$file"
  done
  notice libavcodec/aom_film_grain_template.c '/Copyright © 2018, Niklas Haas/,/\*\//p'
  notice libavutil/uuid.c "/Copyright (C) 1996, 1997 Theodore Ts'o/,/\*\//p"
  notice libavutil/libm.h '1,/\*\//p; /Algorithm taken from the Boost project/,/\*\//p'
  notice libavutil/mathematics.c '/Algorithm taken from the Boost project/,/\*\//p'
  notice libavutil/x86/x86inc.asm '1,/^$/p'
) > "$out/notices/FFmpeg.txt"
(
  cd "$work/nv-codec-headers-$NVHEADERS_VERSION"
  for header in include/ffnvcodec/*.h; do notice "$header"; done
) > "$out/notices/nv-codec-headers.txt"
printf '%s\n' "FFmpeg $FFMPEG_VERSION, nv-codec-headers $NVHEADERS_VERSION" "./configure ${configure[*]}" |
  sed "s|$work/install|<prefix>|" > "$out/BUILD.txt"

# The DLLs must load with only Windows system libraries beside them.
imports=$(x86_64-w64-mingw32-objdump -p "$out/avcodec-62.dll" "$out/avutil-60.dll" | awk '/DLL Name:/ {print $3}' | sort -u)
foreign=$(grep -viE '^(avutil-60\.dll|kernel32\.dll|user32\.dll|bcrypt\.dll|advapi32\.dll|msvcrt\.dll|api-ms-win-.*\.dll)$' <<<"$imports" || true)
if [ -n "$foreign" ]; then echo "Unexpected DLL imports: $foreign" >&2; exit 1; fi
echo "Built into $out:"; ls -l "$out"
