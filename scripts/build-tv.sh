#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
if [[ -z "${JAVA_HOME:-}" && -x /usr/libexec/java_home ]]; then
    export JAVA_HOME="$(/usr/libexec/java_home -v 21 2>/dev/null || /usr/libexec/java_home -v 17)"
fi
if [[ -z "${ANDROID_HOME:-}" && -d "$HOME/Library/Android/sdk" ]]; then
    export ANDROID_HOME="$HOME/Library/Android/sdk"
fi
tv/gradlew -p tv :app:assembleDebug "$@"
mkdir -p dist
cp tv/app/build/outputs/apk/debug/app-debug.apk dist/MiTVCast-TV.apk
echo "$PWD/dist/MiTVCast-TV.apk"
