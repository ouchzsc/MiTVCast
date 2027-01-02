#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
if [[ -z "${JAVA_HOME:-}" && -x /usr/libexec/java_home ]]; then
    export JAVA_HOME="$(/usr/libexec/java_home -v 21 2>/dev/null || /usr/libexec/java_home -v 17)"
fi
if [[ -z "${ANDROID_HOME:-}" && -d "$HOME/Library/Android/sdk" ]]; then
    export ANDROID_HOME="$HOME/Library/Android/sdk"
fi
name=MiTVCast-TV
for arg in "$@"; do
    case "$arg" in
        -PtvGecko=armeabi-v7a|-PtvGecko=arm64-v8a) name="MiTVCast-TV-${arg#*=}" ;;
    esac
done
tv/gradlew -p tv :app:assembleDebug "$@"
mkdir -p dist
cp tv/app/build/outputs/apk/debug/app-debug.apk "dist/$name.apk"
echo "$PWD/dist/$name.apk"
