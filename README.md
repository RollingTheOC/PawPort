# PawPort

Tools for moving Adobe Substance 3D Painter work into PawPaint.

| Folder | What it is |
|---|---|
| [`pawbridge/`](pawbridge/) | **PawBridge**: a Linux desktop app and CLI. It opens `.spp` projects directly (no Painter needed) or Painter's layered PSD exports, shows the model and layers, and writes PawPaint layer bundles. |
| [`pawpaint-plugin/`](pawpaint-plugin/) | `substance_import.lua`, the PawPaint plugin that imports those bundles or plain Substance texture exports. Also `pawpaint_bridge.py`, a Substance Painter plugin that exports layer bundles from inside Painter. |
| [`research/spp-reverse/`](research/spp-reverse/) | Scripts used to reverse-engineer the `.spp` format, including work-in-progress mask reconstruction (`projector.py`, `topology.py`). |

The `.spp` format write-up is in [`pawbridge/docs/SPP_FORMAT.md`](pawbridge/docs/SPP_FORMAT.md).

## Quick start

```bash
cd pawbridge && pip install -r requirements.txt
python3 -m pawbridge --spp MyProject.spp                 # open in the app
python3 -m pawbridge convert MyProject.spp out_folder    # PawPaint bundle + model.obj
```

Then, in PawPaint, open `out_folder/model.obj`, run **Plugins > Substance Import...**, and import `out_folder`. Install `pawpaint-plugin/pawpaint/scripts/substance_import.lua` first; its README explains how.
