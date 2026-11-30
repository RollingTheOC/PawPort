#!/bin/sh
# Builds dist/PawBridge-<version>-x86_64.AppImage from a self-contained .NET build.
# .NET's runtime and Avalonia's native libraries are prebuilt for old glibc versions,
# so the AppImage runs on any current desktop Linux.
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(dirname "$HERE")
TOOLS=$ROOT/build/tools
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props")
mkdir -p "$TOOLS" "$ROOT/dist"

# appimagetool and the AppImage runtime it embeds (fetched once).
fetch() {
    [ -s "$TOOLS/$1" ] || curl -fsSL -o "$TOOLS/$1" "$2"
    chmod +x "$TOOLS/$1"
}
fetch appimagetool-x86_64.AppImage \
    https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage
fetch runtime-x86_64 https://github.com/AppImage/type2-runtime/releases/download/continuous/runtime-x86_64

APPDIR=$ROOT/build/PawBridge.AppDir
rm -rf "$APPDIR"
mkdir -p "$APPDIR/usr/lib"
"$ROOT/dotnet.sh" publish "$ROOT/src/PawBridge" -c Release -r linux-x64 --self-contained \
    -p:DebugType=None -o "$APPDIR/usr/lib/pawbridge"
cp "$HERE/AppRun" "$APPDIR/AppRun"
cp "$HERE/pawbridge.desktop" "$APPDIR/pawbridge.desktop"
cp "$HERE/pawbridge.png" "$APPDIR/pawbridge.png"
chmod -R 755 "$APPDIR"   # .NET publishes files 0744; AppImages are run by other users too
OUT=$ROOT/dist/PawBridge-$VERSION-x86_64.AppImage
ARCH=x86_64 "$TOOLS/appimagetool-x86_64.AppImage" --appimage-extract-and-run --no-appstream \
    --runtime-file "$TOOLS/runtime-x86_64" "$APPDIR" "$OUT"
echo "built $OUT"
