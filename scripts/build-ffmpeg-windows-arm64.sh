#!/usr/bin/env bash
# Cross-compiles the minimal LGPL FFmpeg that OrchardScreen ships for Windows ARM64: avcodec and avutil only,
# with the AAC (including AAC-ELD) and HEVC decoders. ARM64 Windows PCs have no NVIDIA GPU, so there is no NVDEC.
# scripts/build-ffmpeg.sh stays the x64 recipe, which scripts/fetch-ffmpeg.ps1 checks against its pinned archive.
#
#   scripts/build-ffmpeg-windows-arm64.sh <output-dir>
#
# Runs on x86_64 or aarch64 Linux with glibc 2.35 or newer (Ubuntu 22.04: build-essential pkg-config curl xz-utils;
# FFmpeg builds small host tools with the native gcc).
# It downloads a pinned llvm-mingw toolchain. The output holds the DLLs, the license texts, the configure line
# and the exact source archives.
set -euo pipefail

FFMPEG_VERSION=8.1.4
FFMPEG_SHA256=8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac
LLVM_MINGW_VERSION=20261117
case "$(uname -m)" in
  x86_64) LLVM_MINGW_SHA256=e7a15a49a2ea95e9f3d8a9d0cfabe5052a4b10fb4777cc54de5a8c27b64bb701 ;;
  aarch64) LLVM_MINGW_SHA256=6d9442ead9ace3b3e4c3389bfef69f93f873305e0705e6cc60978ac895320872 ;;
  *) echo "build-ffmpeg-windows-arm64.sh runs on x86_64 or aarch64 Linux." >&2; exit 1 ;;
esac

for tool in gcc make pkg-config curl sha256sum tar; do
  command -v "$tool" >/dev/null || { echo "build-ffmpeg-windows-arm64.sh needs $tool on PATH." >&2; exit 1; }
done

recipe_dir=$(cd "$(dirname "$0")" && pwd)
out=$(mkdir -p "${1:?usage: build-ffmpeg-windows-arm64.sh <output-dir>}" && cd "$1" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fetch() { # url file sha256
  curl -fsSL --retry 3 -o "$out/$2" "$1"
  echo "$3  $out/$2" | sha256sum -c - >/dev/null
}
ffmpeg_src=ffmpeg-$FFMPEG_VERSION.tar.xz
toolchain=llvm-mingw-$LLVM_MINGW_VERSION-ucrt-ubuntu-22.04-$(uname -m)
fetch "https://ffmpeg.org/releases/$ffmpeg_src" "$ffmpeg_src" "$FFMPEG_SHA256"
curl -fsSL --retry 3 -o "$work/$toolchain.tar.xz" \
  "https://github.com/mstorsjo/llvm-mingw/releases/download/$LLVM_MINGW_VERSION/$toolchain.tar.xz"
echo "$LLVM_MINGW_SHA256  $work/$toolchain.tar.xz" | sha256sum -c - >/dev/null

tar -xJf "$out/$ffmpeg_src" -C "$work"
tar -xJf "$work/$toolchain.tar.xz" -C "$work"
export PATH="$work/$toolchain/bin:$PATH"
prefix=aarch64-w64-mingw32-

configure=(
  --prefix="$work/install" --target-os=mingw32 --arch=aarch64 --enable-cross-compile
  --cross-prefix="$prefix" --cc="${prefix}clang" --cxx="${prefix}clang++"
  --pkg-config=pkg-config
  --enable-shared --disable-static --disable-autodetect --disable-everything
  --disable-programs --disable-doc --disable-network
  --disable-avformat --disable-avdevice --disable-avfilter --disable-swscale --disable-swresample
  --enable-w32threads
  --enable-decoder=aac,hevc
  --extra-ldflags=-static # the C++ and compiler runtimes go inside the DLLs; the UCRT stays a system DLL
)
(
  cd "$work/ffmpeg-$FFMPEG_VERSION"
  if ! ./configure "${configure[@]}" >"$work/configure.out" 2>&1; then
    tail -n 20 "$work/configure.out" ffbuild/config.log >&2
    exit 1
  fi
  make -j"$(getconf _NPROCESSORS_ONLN)" >/dev/null
  make install >/dev/null
)

cp "$work/install/bin/avcodec-62.dll" "$work/install/bin/avutil-60.dll" "$out/"
"${prefix}strip" "$out/avcodec-62.dll" "$out/avutil-60.dll"
cp "$work/ffmpeg-$FFMPEG_VERSION/COPYING.LGPLv2.1" "$out/LICENSE.txt"
mkdir -p "$out/notices"
cp "$recipe_dir/build-ffmpeg-windows-arm64.sh" "$out/"
cp "$recipe_dir/notices/"{sha2-BSD,winpthreads-COPYING}.txt "$out/notices/"

# The same notices as the x64 build, for the files these libraries contain.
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
) > "$out/notices/FFmpeg.txt"
printf '%s\n' "FFmpeg $FFMPEG_VERSION, llvm-mingw $LLVM_MINGW_VERSION, Windows ARM64" "./configure ${configure[*]}" |
  sed "s|$work/install|<prefix>|" > "$out/BUILD.txt"

# The DLLs must load with only Windows system libraries beside them.
imports=$(llvm-objdump -p "$out/avcodec-62.dll" "$out/avutil-60.dll" | awk '/DLL Name:/ {print $3}' | sort -u)
foreign=$(grep -viE '^(avutil-60\.dll|kernel32\.dll|user32\.dll|bcrypt\.dll|advapi32\.dll|msvcrt\.dll|api-ms-win-.*\.dll)$' <<<"$imports" || true)
if [ -n "$foreign" ]; then echo "Unexpected DLL imports: $foreign" >&2; exit 1; fi
echo "Built into $out:"; ls -l "$out"
