#!/bin/sh
# Runs inside the Dockerfile.appimage container (see build_appimage.sh), with the
# repository mounted at /src.
set -eu
SRC=/src/pawbridge
WORK=$SRC/build/appimage
OUT=$SRC/dist
TOOLS=$SRC/build/tools
VERSION=$(cd "$SRC" && python -c "import pawbridge; print(pawbridge.__version__)")

rm -rf "$WORK"
mkdir -p "$WORK" "$OUT"
python -m PyInstaller --noconfirm --clean --log-level WARN \
    --distpath "$WORK/dist" --workpath "$WORK/pyinstaller" "$SRC/packaging/pawbridge.spec"

APPDIR=$WORK/PawBridge.AppDir
mkdir -p "$APPDIR/usr/lib" "$APPDIR/usr/share/applications" "$APPDIR/usr/share/icons/hicolor/256x256/apps"
cp -a "$WORK/dist/PawBridge" "$APPDIR/usr/lib/pawbridge"
cp "$SRC/packaging/AppRun" "$APPDIR/AppRun"
chmod +x "$APPDIR/AppRun"
cp "$SRC/packaging/pawbridge.desktop" "$APPDIR/pawbridge.desktop"
cp "$SRC/packaging/pawbridge.desktop" "$APPDIR/usr/share/applications/pawbridge.desktop"
cp "$SRC/packaging/pawbridge.png" "$APPDIR/pawbridge.png"
cp "$SRC/packaging/pawbridge.png" "$APPDIR/usr/share/icons/hicolor/256x256/apps/pawbridge.png"
ln -s pawbridge.png "$APPDIR/.DirIcon"

TARGET=$OUT/PawBridge-$VERSION-x86_64.AppImage
rm -f "$TARGET"
ARCH=x86_64 "$TOOLS/appimagetool-x86_64.AppImage" --appimage-extract-and-run --no-appstream \
    --runtime-file "$TOOLS/runtime-x86_64" "$APPDIR" "$TARGET"
echo "built $TARGET"
