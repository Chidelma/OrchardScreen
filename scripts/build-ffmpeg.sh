#!/usr/bin/env bash
# Usage: scripts/build-ffmpeg.sh <rid> <empty-output-dir>
# Ubuntu 22.04 (x86_64 or aarch64): build-essential pkg-config curl xz-utils ca-certificates.
# Add nasm for either x64 target and patchelf for native Linux builds.
set -euo pipefail

FFMPEG_VERSION=8.1.4
FFMPEG_SHA256=8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac
NVHEADERS_VERSION=13.0.19.1
NVHEADERS_SHA256=eab9d02d461035a4baded23d4f2e2834e5b17934820b79cea45baaf0c85383eb
LLVM_MINGW_VERSION=20261117

die() { echo "$*" >&2; exit 1; }
[[ $# == 2 && -n $2 ]] || die "Usage: $0 <win-x64|win-arm64|linux-x64|linux-arm64> <empty-output-dir>"
rid=$1
case "$rid" in
  win-x64|linux-x64) arch=x86_64 ;;
  win-arm64|linux-arm64) arch=aarch64 ;;
  *) die "Unsupported runtime: $rid" ;;
esac
host=$(uname -m)
[[ $(uname -s) == Linux ]] || die "Build $rid on Ubuntu 22.04."
if [[ $rid == linux-* && $host != "$arch" ]]; then
  die "$rid requires a native $arch Linux runner (host: $host)."
fi

recipe_dir=$(cd "$(dirname "$0")" && pwd)
out=$(mkdir -p "$2" && cd "$2" && pwd)
[[ -z $(ls -A "$out") ]] || die "Output directory must be empty: $out"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

fetch() { # url destination sha256
  curl -fsSL "$1" -o "$2"
  echo "$3  $2" | sha256sum -c -
}
ffmpeg_src=ffmpeg-$FFMPEG_VERSION.tar.xz
fetch "https://ffmpeg.org/releases/$ffmpeg_src" "$out/$ffmpeg_src" "$FFMPEG_SHA256"
tar -xf "$out/$ffmpeg_src" -C "$work"

configure=(
  --prefix="$work/install" --pkg-config=pkg-config
  --enable-shared --disable-static --disable-autodetect --disable-everything
  --disable-programs --disable-doc --disable-network
  --disable-avformat --disable-avdevice --disable-avfilter --disable-swscale --disable-swresample
  '--enable-decoder=aac,hevc'
)
cc=gcc
if [[ $rid == win-* ]]; then
  case "$host" in
    x86_64) llvm_sha=e7a15a49a2ea95e9f3d8a9d0cfabe5052a4b10fb4777cc54de5a8c27b64bb701 ;;
    aarch64) llvm_sha=6d9442ead9ace3b3e4c3389bfef69f93f873305e0705e6cc60978ac895320872 ;;
    *) die "llvm-mingw requires an x86_64 or aarch64 Ubuntu host." ;;
  esac
  toolchain=llvm-mingw-$LLVM_MINGW_VERSION-ucrt-ubuntu-22.04-$host
  fetch "https://github.com/mstorsjo/llvm-mingw/releases/download/$LLVM_MINGW_VERSION/$toolchain.tar.xz" \
    "$work/toolchain.tar.xz" "$llvm_sha"
  tar -xf "$work/toolchain.tar.xz" -C "$work"
  export PATH="$work/$toolchain/bin:$PATH"
  prefix=$arch-w64-mingw32-
  cc=${prefix}clang
  configure+=(--target-os=mingw32 --arch="$arch" --enable-cross-compile
    --cross-prefix="$prefix" --cc="$cc" --cxx="${prefix}clang++"
    --enable-w32threads --extra-ldflags=-static '--extra-ldsoflags=-Wl,--verbose')
else
  configure+=(--cc="$cc" --enable-pthreads)
fi
if [[ $rid == win-x64 ]]; then
  headers_src=nv-codec-headers-$NVHEADERS_VERSION.tar.gz
  fetch "https://github.com/FFmpeg/nv-codec-headers/releases/download/n$NVHEADERS_VERSION/$headers_src" \
    "$out/$headers_src" "$NVHEADERS_SHA256"
  tar -xf "$out/$headers_src" -C "$work"
  make -C "$work/nv-codec-headers-$NVHEADERS_VERSION" PREFIX="$work/prefix" install >/dev/null
  export PKG_CONFIG_PATH="$work/prefix/lib/pkgconfig"
  configure+=(--enable-ffnvcodec --enable-cuda --enable-nvdec --enable-hwaccel=hevc_nvdec)
fi

cd "$work/ffmpeg-$FFMPEG_VERSION"
if ! ./configure "${configure[@]}" >"$work/configure.out" 2>&1; then
  tail -n 20 "$work/configure.out" ffbuild/config.log >&2
  exit 1
fi
if ! make -j"$(getconf _NPROCESSORS_ONLN)" >"$work/build.log" 2>&1; then
  tail -n 50 "$work/build.log" >&2
  exit 1
fi
make install >/dev/null

cp COPYING.LGPLv2.1 "$out/LICENSE.txt"
cp "$recipe_dir/build-ffmpeg.sh" "$out/"
mkdir "$out/notices"
# sha.c and sha512.c credit Gifford's BSD SHA-2 implementation on every architecture.
cp "$recipe_dir/notices/sha2-BSD.txt" "$out/notices/"
# Audited against the .o files and their .d dependencies in both built libraries.
# The source archives are hash-pinned, including the non-leading notices selected here.
notice() {
  printf '\n%s\n\n' "$1"
  sed -n "${2:-1,/\*\//p}" "$1"
}
(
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
  if [[ $arch == x86_64 ]]; then notice libavutil/x86/x86inc.asm '1,/^$/p'; fi
) > "$out/notices/FFmpeg.txt"

if [[ $rid == win-x64 ]]; then
  (cd "$work/nv-codec-headers-$NVHEADERS_VERSION" && for h in include/ffnvcodec/*.h; do notice "$h"; done) \
    > "$out/notices/nv-codec-headers.txt"
fi
{
  echo "FFmpeg $FFMPEG_VERSION ($rid)"
  if [[ $rid == win-x64 ]]; then echo "nv-codec-headers $NVHEADERS_VERSION"; fi
  if [[ $rid == win-* ]]; then echo "$toolchain"; fi
  "$cc" --version
  printf './configure'
  printf ' %q' "${configure[@]}"
  printf '\n'
} > "$out/BUILD.txt"

if [[ $rid == win-* ]]; then
  # LLD's Loaded records (unlike Reading) identify extracted archive members. Both DLL
  # pairs pull in the MinGW CRT and compiler-rt's chkstk.S.obj. Neither uses winpthreads,
  # libc++ nor libunwind. Re-check the pinned Linux toolchain on each build.
  archives=$(sed -nE 's/^ld\.lld: Loaded ([^( ]+)\(.*/\1/p' "$work/build.log" | sort -u)
  expected=$(printf '%s\n' "libclang_rt.builtins-$arch.a" libmingw32.a libmingwex.a libmsvcrt.a | sort)
  [[ $archives == "$expected" ]] || die "Review static runtime notices for $rid. LLD loaded: $archives"
  printf 'Linked runtime archives:\n%s\n' "$archives" >> "$out/BUILD.txt"
  cp "$work/$toolchain/$arch-w64-mingw32/share/mingw32/COPYING.MinGW-w64-runtime.txt" "$out/notices/"
  # compiler-rt/LICENSE.TXT from llvmorg-23.1.6, the LLVM in llvm-mingw 20261117.
  cp "$recipe_dir/notices/compiler-rt-LICENSE.txt" "$out/notices/"
  cp "$work/install/bin/"{avcodec-62,avutil-60}.dll "$out/"
  imports=$(llvm-objdump -p "$out/"*.dll | awk '/DLL Name:/ {print tolower($3)}' | sort -u)
  allowed='^(avutil-60\.dll|kernel32\.dll|user32\.dll|bcrypt\.dll|advapi32\.dll|msvcrt\.dll|api-ms-win-.*\.dll)$'
else
  for lib in libavcodec.so.62 libavutil.so.60; do
    cp -L "$work/install/lib/$lib" "$out/$lib"
    strip --strip-unneeded "$out/$lib"
    patchelf --set-rpath "\$ORIGIN" "$out/$lib"
  done
  imports=$(readelf -d "$out/"*.so.* | sed -n 's/.*(NEEDED).*\[\([^]]*\)\].*/\1/p' | sort -u)
  allowed='^(libavutil\.so\.60|libc\.so\.6|libm\.so\.6|libpthread\.so\.0|libdl\.so\.2|ld-linux.*\.so\.[0-9]+)$'
fi
[[ -n $imports ]] || die "No shared library dependencies found for $rid."
foreign=$(grep -Ev "$allowed" <<<"$imports" || true)
[[ -z $foreign ]] || die "Unexpected $rid dependencies: $foreign"
