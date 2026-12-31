#!/bin/bash
# Keep the build local, including the SwiftPM manifest cache.
set -eu
cd "$(dirname "$0")/.."
if [[ -z "${DEVELOPER_DIR:-}" && -x /Library/Developer/CommandLineTools/usr/bin/swiftc ]]; then
    export DEVELOPER_DIR=/Library/Developer/CommandLineTools
fi
export CLANG_MODULE_CACHE_PATH="$PWD/.build/local-cache"
export SWIFTPM_MODULECACHE_OVERRIDE="$CLANG_MODULE_CACHE_PATH"
mkdir -p "$CLANG_MODULE_CACHE_PATH"
command="$1"
shift
if [[ "$command" == test && "${DEVELOPER_DIR:-}" == /Library/Developer/CommandLineTools ]]; then
    frameworks="$DEVELOPER_DIR/Library/Developer/Frameworks"
    set -- --disable-xctest -Xswiftc "-F$frameworks" -Xlinker -rpath -Xlinker "$frameworks" \
           -Xlinker -rpath -Xlinker "$DEVELOPER_DIR/Library/Developer/usr/lib" \
           -Xswiftc -plugin-path -Xswiftc "$DEVELOPER_DIR/usr/lib/swift/host/plugins/testing" "$@"
fi
case "$command" in
    build|test)
        scripts/build-desktop.sh
        exec /usr/bin/swift "$command" --disable-sandbox --cache-path .build/cache \
           --config-path .build/config --security-path .build/security "$@"
        ;;
    *) exec /usr/bin/swift "$command" "$@" ;;
esac
