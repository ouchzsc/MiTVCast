#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
scripts/swift.sh build -c release --product MiTVCast
stage=$(mktemp -d "$PWD/.build/package.XXXXXXXX")
app="$stage/MiTVCast.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp Resources/Info.plist "$app/Contents/"
mkdir -p "$app/Contents/Resources/DeviceArt"
cp Resources/DeviceArt/{mac,win,tv,mark}.png "$app/Contents/Resources/DeviceArt/"
cp .build/release/MiTVCast "$app/Contents/MacOS/"
# Remove local source and object paths before signing the distributable.
if [[ -z "${DEVELOPER_DIR:-}" && -x /Library/Developer/CommandLineTools/usr/bin/strip ]]; then
    /Library/Developer/CommandLineTools/usr/bin/strip -S "$app/Contents/MacOS/MiTVCast"
else
    /usr/bin/strip -S "$app/Contents/MacOS/MiTVCast"
fi
scripts/swift.sh scripts/Icon.swift
iconutil -c icns .build/MiTVCast.iconset -o "$app/Contents/Resources/MiTVCast.icns"
if [[ "${1:-}" == "--with-audio" ]]; then
    # Local builds only. Keep the optional standalone tool out of Git.
    tools="$PWD/.build/audio-tools"
    if [[ ! -d "$tools/imageio_ffmpeg/binaries" ]]; then
        python3 -m pip install --only-binary=:all: --no-deps --target "$tools" imageio-ffmpeg==0.6.0
    fi
    binary=("$tools"/imageio_ffmpeg/binaries/ffmpeg-macos-*)
    mkdir -p "$app/Contents/Helpers"
    install -m 755 "${binary[0]}" "$app/Contents/Helpers/ffmpeg"
    codesign --force --sign - "$app/Contents/Helpers/ffmpeg"
    "$app/Contents/Helpers/ffmpeg" -version > /dev/null 2>&1
    "$app/Contents/Helpers/ffmpeg" -L > "$app/Contents/Resources/FFmpeg-license.txt" 2>&1
    test -s "$app/Contents/Resources/FFmpeg-license.txt"
fi
codesign --force --sign - "$app"
codesign --verify --deep --strict "$app"
mkdir -p dist
if [[ -d dist/MiTVCast.app ]]; then mv dist/MiTVCast.app "$stage/previous.app"; fi
mv "$app" dist/
echo "$PWD/dist/MiTVCast.app"
