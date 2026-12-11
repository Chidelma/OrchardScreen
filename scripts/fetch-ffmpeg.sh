#!/usr/bin/env bash
set -euo pipefail

die() { echo "$*" >&2; exit 1; }
[[ $# -le 1 ]] || die "Usage: $0 [rid]"
rid=${1-}
if [[ $# == 0 ]]; then
  case "$(uname -s)-$(uname -m)" in
    Linux-x86_64) rid=linux-x64 ;;
    Linux-aarch64) rid=linux-arm64 ;;
    *) die "Pass an explicit FFmpeg runtime on this host." ;;
  esac
fi
case "$rid" in
  linux-x64|linux-arm64) ext=tar.gz ;;
  win-x64|win-arm64) ext=zip ;;
  *) die "Unsupported runtime: $rid" ;;
esac

scripts=$(cd "$(dirname "$0")" && pwd)
# One sha256sum line per RID. An all-zero hash marks an unpublished revision.
pattern="^([0-9a-f]{64})  ((ffmpeg-[0-9]+\.[0-9]+\.[0-9]+-r[0-9]+)-$rid\.${ext//./\\.})$"
matches=0
while IFS= read -r line; do
  if [[ ${line%$'\r'} =~ $pattern ]]; then
    hash=${BASH_REMATCH[1]} file=${BASH_REMATCH[2]} tag=${BASH_REMATCH[3]}
    matches=$((matches + 1))
  fi
done < "$scripts/ffmpeg.sha256"
[[ $matches == 1 ]] || die "Expected one $rid archive in scripts/ffmpeg.sha256."
[[ ! $hash =~ ^0+$ ]] || die "Placeholder SHA256 for $file. Fill scripts/ffmpeg.sha256 from the published $tag release."

parent="$scripts/../third_party/ffmpeg"
mkdir -p "$parent"
work=$(mktemp -d "$parent/.fetch-$rid.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
cd "$work"
curl -fsSL "https://github.com/shenxianovo/OrchardScreen/releases/download/$tag/$file" -o "$file"
echo "$hash  $file" | sha256sum -c -
mkdir unpack
case "$ext" in
  zip) unzip -q "$file" -d unpack ;;
  tar.gz) tar -xzf "$file" -C unpack ;;
esac
# The recipe and the notices it copies from this checkout must be what built the archive.
recipe=(build-ffmpeg.sh notices/sha2-BSD.txt)
[[ $rid == win-* ]] && recipe+=(notices/compiler-rt-LICENSE.txt)
for file in "${recipe[@]}"; do
  cmp -s "unpack/$file" "$scripts/$file" ||
    die "FFmpeg recipe mismatch in $file. Cut a new ffmpeg-* revision and update scripts/ffmpeg.sha256."
done
rm -rf "${parent:?}/$rid"
mv unpack "$parent/$rid"
