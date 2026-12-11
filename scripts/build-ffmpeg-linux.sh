#!/usr/bin/env bash
# Builds the minimal LGPL FFmpeg that OrchardScreen ships for Linux: avcodec and avutil only, with the AAC
# (including AAC-ELD) and HEVC decoders and HEVC NVDEC, the same set as scripts/build-ffmpeg.sh for Windows.
#
#   scripts/build-ffmpeg-linux.sh <x86_64|aarch64> <output-dir>
#
# Run it on Ubuntu 22.04, so the libraries need glibc 2.35 at most. It builds natively for the machine's own
# architecture and cross-compiles for the other one. Needs gcc, make, pkg-config, curl, sha256sum and patchelf,
# plus nasm for x86_64 and gcc-<arch>-linux-gnu when cross-compiling (Ubuntu: build-essential pkg-config curl
# patchelf nasm, and for cross builds gcc-x86-64-linux-gnu libc6-dev-amd64-cross or gcc-aarch64-linux-gnu
# libc6-dev-arm64-cross). The output holds the two libraries, the license
# texts, the configure line and the exact source archives.
set -euo pipefail

FFMPEG_VERSION=8.1.4
FFMPEG_SHA256=8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac
NVHEADERS_VERSION=13.0.19.1
NVHEADERS_SHA256=eab9d02d461035a4baded23d4f2e2834e5b17934820b79cea45baaf0c85383eb

arch=${1:?usage: build-ffmpeg-linux.sh <x86_64|aarch64> <output-dir>}
case "$arch" in x86_64|aarch64) ;; *) echo "Unsupported architecture: $arch" >&2; exit 1 ;; esac
cross=()
prefix=
if [ "$arch" != "$(uname -m)" ]; then
  prefix=$arch-linux-gnu-
  cross=(--enable-cross-compile --target-os=linux --arch="$arch" --cross-prefix="$prefix")
fi
tools=("${prefix}gcc" "${prefix}strip" "${prefix}readelf" make pkg-config curl sha256sum patchelf)
[ "$arch" = x86_64 ] && tools+=(nasm)
for tool in "${tools[@]}"; do
  command -v "$tool" >/dev/null || { echo "build-ffmpeg-linux.sh needs $tool on PATH." >&2; exit 1; }
done

recipe_dir=$(cd "$(dirname "$0")" && pwd)
out=$(mkdir -p "${2:?usage: build-ffmpeg-linux.sh <x86_64|aarch64> <output-dir>}" && cd "$2" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fetch() { # url file sha256
  curl -fsSL --retry 3 -o "$out/$2" "$1"
  echo "$3  $out/$2" | sha256sum -c - >/dev/null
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
  --prefix="$work/install" "${cross[@]}"
  --pkg-config=pkg-config
  --enable-shared --disable-static --disable-autodetect --disable-everything
  --disable-programs --disable-doc --disable-network
  --disable-avformat --disable-avdevice --disable-avfilter --disable-swscale --disable-swresample
  --enable-pthreads
  --enable-decoder=aac,hevc
  --enable-ffnvcodec --enable-cuda --enable-nvdec --enable-hwaccel=hevc_nvdec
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

libraries=(libavcodec.so.62 libavutil.so.60)
for library in "${libraries[@]}"; do
  cp -L "$work/install/lib/$library" "$out/$library"
  "${prefix}strip" --strip-unneeded "$out/$library"
  # The app loads avcodec by path; its avutil dependency must resolve next to it.
  patchelf --set-rpath '$ORIGIN' "$out/$library"
done
cp "$work/ffmpeg-$FFMPEG_VERSION/COPYING.LGPLv2.1" "$out/LICENSE.txt"
mkdir -p "$out/notices"
cp "$recipe_dir/build-ffmpeg-linux.sh" "$out/"

# The same notices as the Windows build, for the files these libraries contain.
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
  [ "$arch" = x86_64 ] && notice libavutil/x86/x86inc.asm '1,/^$/p'
  true
) > "$out/notices/FFmpeg.txt"
(
  cd "$work/nv-codec-headers-$NVHEADERS_VERSION"
  for header in include/ffnvcodec/*.h; do notice "$header"; done
) > "$out/notices/nv-codec-headers.txt"
printf '%s\n' "FFmpeg $FFMPEG_VERSION, nv-codec-headers $NVHEADERS_VERSION, $arch" "./configure ${configure[*]}" |
  sed "s|$work/install|<prefix>|" > "$out/BUILD.txt"

# The libraries must load with only glibc beside them; NVDEC opens libcuda itself when it is present.
needed=$("${prefix}readelf" -d "$out"/lib*.so.* | awk '/NEEDED/ {gsub(/[\[\]]/, "", $5); print $5}' | sort -u)
foreign=$(grep -vE '^(libavutil\.so\.60|libc\.so\.6|libm\.so\.6|libpthread\.so\.0|libdl\.so\.2|ld-linux.*\.so\.[0-9]+)$' <<<"$needed" || true)
if [ -n "$foreign" ]; then echo "Unexpected library dependencies: $foreign" >&2; exit 1; fi
echo "Built into $out:"; ls -l "$out"
