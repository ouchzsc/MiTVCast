#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
if [[ -z "${JAVA_HOME:-}" && -x /usr/libexec/java_home ]]; then
    export JAVA_HOME="$(/usr/libexec/java_home -v 21 2>/dev/null || /usr/libexec/java_home -v 17)"
fi
if [[ -z "${ANDROID_HOME:-}" && -d "$HOME/Library/Android/sdk" ]]; then
    export ANDROID_HOME="$HOME/Library/Android/sdk"
fi
if [[ -z "${MITVCAST_GO:-}" ]] && ! command -v go >/dev/null; then
    if [[ ! -x .build/bt/go/bin/go ]]; then
        echo 'Install Go 1.26.12 or newer, or set MITVCAST_GO to the go executable.' >&2
        exit 1
    fi
    export MITVCAST_GO="$PWD/.build/bt/go/bin/go"
    export GOPATH="$PWD/.build/bt/gopath" GOCACHE="$PWD/.build/bt/gocache"
fi
tv/gradlew -p tv :app:assembleDebug "$@"
mkdir -p dist
cp tv/app/build/outputs/apk/debug/app-debug.apk dist/MiTVCast-TV.apk
echo "$PWD/dist/MiTVCast-TV.apk"
