#!/bin/sh
# Usage: mozjpeg.sh <tag> <expected commit>. Builds a static, stripped mozjpeg cjpeg at /build/cjpeg-static.
set -eu
apk add --no-cache build-base cmake nasm git
git clone --depth 1 --branch "$1" https://github.com/mozilla/mozjpeg.git /src
[ "$(git -C /src rev-parse HEAD)" = "$2" ] || { echo "mozjpeg $1 is not commit $2" >&2; exit 1; }
cmake -S /src -B /build -DCMAKE_BUILD_TYPE=Release -DENABLE_SHARED=FALSE -DPNG_SUPPORTED=FALSE -DCMAKE_EXE_LINKER_FLAGS=-static
cmake --build /build --target cjpeg-static -j"$(nproc)"
strip /build/cjpeg-static
/build/cjpeg-static -version
