#!/bin/sh
# Builds dist/PawBridge-<version>.exe: one self-contained file, no .NET install needed.
# .NET builds Windows apps on Linux too, so this runs anywhere ./dotnet.sh does.
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(dirname "$HERE")
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props")
OUT=$ROOT/build/win
rm -rf "$OUT"
"$ROOT/dotnet.sh" publish "$ROOT/src/PawBridge" -c Release -r win-x64 --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -o "$OUT"
mkdir -p "$ROOT/dist"
mv -f "$OUT/PawBridge.exe" "$ROOT/dist/PawBridge-$VERSION.exe"
echo "built $ROOT/dist/PawBridge-$VERSION.exe"
