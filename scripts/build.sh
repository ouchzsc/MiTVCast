#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
scripts/swift.sh build -c release --product MiTVCast
app="$PWD/dist/MiTVCast.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp Resources/Info.plist "$app/Contents/"
cp .build/release/MiTVCast "$app/Contents/MacOS/"
scripts/swift.sh scripts/Icon.swift
iconutil -c icns .build/MiTVCast.iconset -o "$app/Contents/Resources/MiTVCast.icns"
codesign --force --sign - "$app"
codesign --verify --strict "$app"
echo "$app"
