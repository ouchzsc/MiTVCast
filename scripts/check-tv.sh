#!/bin/bash
set -eu
cd "$(dirname "$0")/.."
if [[ -z "${DEVELOPER_DIR:-}" && -x /Library/Developer/CommandLineTools/usr/bin/swiftc ]]; then
    export DEVELOPER_DIR=/Library/Developer/CommandLineTools
fi
mkdir -p .build/local-cache
swiftc -swift-version 5 -module-cache-path .build/local-cache Sources/CastCore/*.swift scripts/CheckTV.swift -o .build/check-tv
exec .build/check-tv "$@"
