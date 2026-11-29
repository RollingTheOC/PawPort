#!/bin/sh
# Builds pawbridge/dist/PawBridge-<version>-x86_64.AppImage.
#
# Needs Docker. The build runs in a Debian 11 container so the AppImage runs on
# glibc 2.31 and newer (Ubuntu 20.04+, Debian 11+, Fedora 32+, Arch, ...), like PawPaint.
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(dirname "$HERE")
REPO=$(dirname "$ROOT")
TOOLS=$ROOT/build/tools
mkdir -p "$TOOLS"

# appimagetool and the AppImage runtime it embeds (fetched once).
fetch() {
    [ -s "$TOOLS/$1" ] || curl -fsSL -o "$TOOLS/$1" "$2"
    chmod +x "$TOOLS/$1"
}
fetch appimagetool-x86_64.AppImage \
    https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage
fetch runtime-x86_64 https://github.com/AppImage/type2-runtime/releases/download/continuous/runtime-x86_64

docker build -t pawbridge-appimage -f "$HERE/Dockerfile.appimage" "$HERE"
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp -v "$REPO:/src" \
    pawbridge-appimage sh /src/pawbridge/packaging/appimage_inside.sh
