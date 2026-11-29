#!/bin/sh
# Builds pawbridge/dist/PawBridge-<version>.exe on Linux, with the official Windows
# Python under Wine. A Wine prefix of its own (pawbridge/build/wine) keeps ~/.wine
# untouched, and Wine runs without a display, so no windows open.
#
# On Windows itself, the same build is:
#   pip install -r pawbridge\packaging\requirements-build.txt
#   set PAWBRIDGE_ONEFILE=1
#   python -m PyInstaller --noconfirm pawbridge\packaging\pawbridge.spec
set -eu
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(dirname "$HERE")
TOOLS=$ROOT/build/tools
PY_VERSION=3.12.10

export WINEPREFIX="$ROOT/build/wine" WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml="
w() { env -u DISPLAY -u WAYLAND_DISPLAY wine "$@"; }
PYEXE='C:\python\python.exe'

if [ ! -f "$WINEPREFIX/drive_c/python/python.exe" ]; then
    mkdir -p "$TOOLS"
    PKG=$TOOLS/python.$PY_VERSION.nupkg
    [ -s "$PKG" ] || curl -fsSL -o "$PKG" \
        "https://api.nuget.org/v3-flatcontainer/python/$PY_VERSION/python.$PY_VERSION.nupkg"
    env -u DISPLAY -u WAYLAND_DISPLAY wineboot -i
    # python.org's NuGet package: a complete Python in tools/, no installer to run.
    rm -rf "$TOOLS/python-nupkg"
    python3 -c "import sys, zipfile; z = zipfile.ZipFile(sys.argv[1]); \
z.extractall(sys.argv[2], [n for n in z.namelist() if n.startswith('tools/')])" "$PKG" "$TOOLS/python-nupkg"
    mv "$TOOLS/python-nupkg/tools" "$WINEPREFIX/drive_c/python"
    rm -rf "$TOOLS/python-nupkg"
fi

w "$PYEXE" -m pip --version >/dev/null 2>&1 || w "$PYEXE" -m ensurepip
w "$PYEXE" -m pip install --disable-pip-version-check --no-warn-script-location -q \
    -r "$(winepath -w "$HERE/requirements-build.txt")"

VERSION=$(cd "$ROOT" && python3 -c "import pawbridge; print(pawbridge.__version__)")
WORK=$ROOT/build/windows
rm -rf "$WORK"
mkdir -p "$WORK" "$ROOT/dist"
PAWBRIDGE_ONEFILE=1 w "$PYEXE" -m PyInstaller --noconfirm --clean --log-level WARN \
    --distpath "$(winepath -w "$WORK/dist")" --workpath "$(winepath -w "$WORK/pyinstaller")" \
    "$(winepath -w "$HERE/pawbridge.spec")"
mv -f "$WORK/dist/PawBridge.exe" "$ROOT/dist/PawBridge-$VERSION.exe"
echo "built $ROOT/dist/PawBridge-$VERSION.exe"
