# PawBridge 2 (.NET, testing)

A rewrite of [PawBridge](../pawbridge/) in C# on .NET 10, with an [Avalonia](https://avaloniaui.net/) window. It does the same job: it turns Substance 3D Painter projects (`.spp`) and layered PSD exports into PawPaint layer bundles. It's built to run natively on Windows:

- **One `PawBridge.exe`, 49 MB**, with no Python inside, so nothing unpacks on every start. Windows' own OpenGL path (ANGLE) draws the 3D view.
- **No native libraries to bundle.** `.spp` containers are read with [PureHDF](https://github.com/Apollo3zehn/PureHDF) instead of h5py, and PSDs with a PSD reader of its own instead of psd-tools.
- **About 4× faster, with a third of the memory.** `Genesis.spp` (six 4K texture sets): 45 s and 3.7 GB, against 178 s and 11 GB for the Python version.

This version is on the `pawbridge-next` branch for testing. The Python version in `pawbridge/` stays the release until this one has had real use.

## Same output as the Python version

The Python version is the reference:

- **Synthetic test projects:** both versions write the same bundles, from the same manifests to identical pixels in every map and the same `model.obj`.
- **Real projects** (three samples, both Painter document formats):
  - Every statistic matches: distinct values, candidate states, clean and soft shares, and the per-set match figures.
  - The per-texel layer assignment of the solve matches exactly.
  - Masks differ only where several layers with the same colour fit a soft edge equally well. numpy's unstable sort picks one at random; this version picks the lowest layer.

## Running it

From a release: run `PawBridge.exe` (Windows) or `PawBridge-<version>-x86_64.AppImage` (Linux). Both also convert without a window:

    PawBridge convert MyProject.spp out_folder
    PawBridge convert path/to/psd_exports out_folder --materials Robot_Body=Body

`PawBridge convert --help` lists the options. They are the same as the Python version's.

From source: `./dotnet.sh` installs the .NET 10 SDK into `build/dotnet` on first use, so nothing is installed system-wide. With your own .NET 10 SDK, use `dotnet` the same way.

    ./dotnet.sh run --project src/PawBridge                      # the window
    ./dotnet.sh run --project src/PawBridge -- convert IN OUT    # no window
    ./dotnet.sh run --project tests/PawBridge.Tests -c Release   # all tests

## Tests

`tests/PawBridge.Tests` is a port of the Python tests:

- **Fixtures:** it writes its own test PSDs, `.spp` projects (both document formats, with stale cache entries) and a GLB.
- **Core checks:** the conversions are compared with PawPaint's compositing as it was measured in PawPaint itself.
- **Window checks:** the window is driven on Avalonia's headless platform, so these run in CI on Windows and Linux.
- **Real projects:** `--spp FILE.spp` adds the checks on a real Painter project.

## Building releases

    sh packaging/build_windows.sh    # dist/PawBridge-<version>.exe (from Linux too)
    sh packaging/build_appimage.sh   # dist/PawBridge-<version>-x86_64.AppImage

`.github/workflows/build-pawbridge-net.yml` runs the tests on Windows and Linux and builds both on every push to `pawbridge-next`.

## Differences from the Python version

- Collada (`.dae`) models aren't read; export OBJ or GLB instead. OBJ, GLB, glTF, PLY, STL and OFF all work.
- 16-bit PSD masks keep their 16 bits. The Python version clipped them through an 8-bit conversion.
- Painter's cached maps are decoded when needed instead of all at load, and settings live in a JSON file (`%APPDATA%\PawBridge` or `~/.config/PawBridge`).

## Layout

| Path | What's there |
|---|---|
| `src/PawBridge.Core` | Everything but the window: `.spp` reading (`Spp/`), the layer rebuild (`Spp/Rebuild.cs`), PSDs (`Psd/`), previews, bundle export, models |
| `src/PawBridge` | The Avalonia app: window, 3D view (OpenGL 3 / ES 3), dialogs, and the `convert` command line |
| `tests/PawBridge.Tests` | Tests, with the fixture writers |
| `packaging/` | Build scripts, the AppImage's files, a Docker image for screenshots on a virtual X server |

The `.spp` format notes are in [../pawbridge/docs/SPP_FORMAT.md](../pawbridge/docs/SPP_FORMAT.md).
