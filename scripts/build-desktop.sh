#!/bin/bash
# Reproduce a self-contained arm64 streamer. Nothing is installed system-wide.
set -euo pipefail
cd "$(dirname "$0")/.."
work=${MITV_DESKTOP_BUILD:-"$PWD/.build/desktop-mac"}
revision=44e770af3c04c440bca21856785bde3e936bf163
export MACOSX_DEPLOYMENT_TARGET=14.0
if [[ -z "${DEVELOPER_DIR:-}" && -x /Library/Developer/CommandLineTools/usr/bin/clang ]]; then
    export DEVELOPER_DIR=/Library/Developer/CommandLineTools
fi
stamp=$(shasum -a 256 "$0" | cut -d' ' -f1)
mkdir -p "$work"
cd "$work"
prefix="$PWD/prefix"
if [[ -f stamp && "$(cat stamp)" = "$stamp" && -f prefix/lib/libdesktop.a && -f common/src/Limelight.h ]]; then exit 0; fi
[[ $(uname -m) = arm64 ]] || { echo "The desktop build requires an Apple Silicon Mac." >&2; exit 1; }
command -v cmake >/dev/null || { echo "Install CMake to build the desktop client." >&2; exit 1; }
fetch() {
    local archive=${1##*/}
    if [[ ! -f "$archive" ]]; then
        curl -fLsS --proto '=https' --proto-redir '=https' --retry 3 -o "$archive.part" "$1"
        mv "$archive.part" "$archive"
    fi
    echo "$2  $archive" | shasum -a 256 -c -
    tar -xf "$archive"
}
jobs=8
if [[ ! -d common/.git ]]; then
    git init -q common
    git -C common remote add origin https://github.com/moonlight-stream/moonlight-common-c.git
fi
if [[ "$(git -C common rev-parse --verify HEAD 2>/dev/null || true)" != "$revision" ]]; then
    git -C common fetch --depth=1 origin "$revision"
    git -C common checkout --detach "$revision"
fi
git -C common submodule update --init --depth=1
[[ -z "$(git -C common status --porcelain)" ]] || { echo "Unexpected local changes to Moonlight source." >&2; exit 1; }
fetch https://github.com/openssl/openssl/releases/download/openssl-3.6.5/openssl-3.6.5.tar.gz a2157c2830efdec3788939b00c9b0638306d3f0bbb76dc4832ee503bb397df98
(
    cd openssl-3.6.5
    ./Configure darwin64-arm64-cc no-shared no-tests no-apps no-module no-autoload-config --openssldir=/etc/ssl --prefix="$prefix"
    make -j"$jobs" build_libs
    make install_dev
)
args=(-DCMAKE_INSTALL_PREFIX="$prefix" -DCMAKE_OSX_DEPLOYMENT_TARGET=14.0 -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF -DCMAKE_POLICY_VERSION_MINIMUM=3.5)
ssl=(-DOPENSSL_ROOT_DIR="$prefix" -DOPENSSL_USE_STATIC_LIBS=TRUE)
fetch https://curl.se/download/curl-8.24.0.tar.xz fc2186817a3966cc99567da5d7284bcd5ed0538d654a634f666ebeeeebe4b174
cmake -S curl-8.24.0 -B curl-build "${args[@]}" "${ssl[@]}" -DBUILD_CURL_EXE=OFF -DBUILD_TESTING=OFF \
    -DBUILD_STATIC_LIBS=ON -DCURL_USE_OPENSSL=ON -DCURL_USE_LIBPSL=OFF -DCURL_USE_LIBSSH2=OFF \
    -DHTTP_ONLY=ON -DCURL_BROTLI=OFF -DCURL_ZSTD=OFF -DUSE_LIBIDN2=OFF -DUSE_NGHTTP2=OFF \
    -DCURL_DISABLE_LDAP=ON -DCURL_DISABLE_LDAPS=ON -DCURL_USE_APPLE_IDN=OFF -DCURL_ZLIB=OFF
cmake --build curl-build -j"$jobs" --target install
fetch https://downloads.xiph.org/releases/opus/opus-1.6.1.tar.gz 6ffcb593207be92584df15b32466ed64bbec99109f007c82205f0194572411a1
cmake -S opus-1.6.1 -B opus-build "${args[@]}" -DOPUS_BUILD_TESTING=OFF
cmake --build opus-build -j"$jobs" --target install
cmake -S common -B common-build "${args[@]}" "${ssl[@]}"
cmake --build common-build -j"$jobs"
libtool -static -o "$prefix/lib/libdesktop.a" common-build/libmoonlight-common-c.a common-build/enet/libenet.a \
    "$prefix"/lib/lib{opus,curl,ssl,crypto}.a
cat common/LICENSE.txt common/enet/LICENSE common/nanors/LICENSE openssl-3.6.5/LICENSE.txt curl-8.24.0/COPYING opus-1.6.1/COPYING > licenses.txt
echo "$stamp" > stamp
