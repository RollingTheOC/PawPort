# PawPort

Tools for moving Adobe Substance 3D Painter work into PawPaint.

| Folder | What it is |
|---|---|
| [`pawbridge/`](pawbridge/) | **PawBridge**: a desktop app and CLI for Linux (AppImage) and Windows (.exe). It opens `.spp` projects directly (no Painter needed), rebuilding their layer stacks as PawPaint layers, or Painter's layered PSD exports. It shows the model and layers, and writes PawPaint layer bundles. |
| [`pawpaint-plugin/`](pawpaint-plugin/) | `substance_import.lua`, the PawPaint plugin that imports those bundles or plain Substance texture exports. Also `pawpaint_bridge.py`, a Substance Painter plugin that exports layer bundles from inside Painter. |
| [`research/spp-reverse/`](research/spp-reverse/) | Scripts used to reverse-engineer the `.spp` format, including work-in-progress mask reconstruction (`projector.py`, `topology.py`). |

The `.spp` format write-up is in [`pawbridge/docs/SPP_FORMAT.md`](pawbridge/docs/SPP_FORMAT.md).

## Quick start

Run the AppImage (Linux) or the .exe (Windows) built by `pawbridge/packaging/` (see [PawBridge's README](pawbridge/README.md#install)). In the app, **Help > Install PawPaint Plugin...** sets up PawPaint's side. From source:

```bash
cd pawbridge && pip install -r requirements.txt
python3 -m pawbridge --spp MyProject.spp                 # open in the app
python3 -m pawbridge convert MyProject.spp out_folder    # PawPaint bundle + model.obj
```

Then, in PawPaint, open `out_folder/model.obj`, run **Plugins > Substance Import...**, and import `out_folder`. Install `pawpaint-plugin/pawpaint/scripts/substance_import.lua` first; its README explains how.
