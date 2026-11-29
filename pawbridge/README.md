# PawBridge (Linux)

A desktop app that turns **Substance 3D Painter layered PSD exports** into **PawPaint layer bundles**. It does the job of the `pawpaint_bridge.py` Painter plugin, but runs on its own, so it works on Linux. It shows your model and full layer stack, and lets you hide layers and masks before exporting.

![PawBridge](docs/screenshot.png)

## Opening `.spp` files directly (new)

PawBridge reads Painter project files with no Painter install. The format was reverse-engineered; see [docs/SPP_FORMAT.md](docs/SPP_FORMAT.md).

```bash
python3 -m pawbridge --spp ~/projects/robot.spp            # open in the app
python3 -m pawbridge convert ~/projects/robot.spp ~/out     # write a PawPaint bundle and model.obj
```

What you get:
- **Painter result (exact):** Painter's final, cached Base Color, Height and Roughness (or whichever channels the file cached), pixel for pixel.
- **The mesh**, written as `model.obj`. Open this model in PawPaint, then import the bundle.
- **Painter's layer stack, for reference:** names, folders, fill colours, and what each mask is built from. It's listed in the app and log, but not converted to pixels.

Painter stores layers as *recipes*: brush strokes, polygon-fill clicks and procedural `.sbsar` graphs that its engines replay. So individual layers can't be rebuilt exactly without Painter. Channels Painter didn't cache (often Metallic and Normal) are left at PawPaint's defaults. If an `.spp` has no cache at all, open and save it once in Painter.

## Why PSDs as well?

Painter's **PSD export** writes one layered PSD per channel, with each layer's real pixels. Use it when you need *separate, editable layers* in PawPaint. You need Painter (on any OS) once to export the PSDs; everything after that runs on Linux.

## Install

```bash
sudo apt install libegl1 libgl1 libxkbcommon-x11-0 libxcb-cursor0   # Qt/OpenGL runtime (Debian/Ubuntu)
pip install -r requirements.txt        # or: pip install .
```

## Workflow

1. **In Substance Painter**: File > Export Textures. Set the file type to **PSD**, use a preset with separate maps (for example *PBR Metallic Roughness*, not packed ORM), and export.
   You get files like `Robot_Body_BaseColor.psd`, `Robot_Body_Roughness.psd`, `Robot_Body_Height.psd`.
2. **Export your model** as OBJ or GLB, with the same material names as your texture sets. FBX can't be read here; convert it in Blender.
3. **Run PawBridge**:
   ```bash
   python3 -m pawbridge                     # or just: pawbridge
   python3 -m pawbridge --psd ~/exports/robot --model ~/models/robot.glb
   ```
4. Use **Open PSD folder** and **Open model**, then adjust the layers (see below).
5. Click **Export PawPaint bundle** and choose a folder.
6. **In PawPaint**: open the model, then go to Plugins > Substance Import..., enter that folder, press Enter, and click Import. This uses `substance_import.lua` from the *pawpaint-substance-import* project.

## The window

| Area | What it shows |
|---|---|
| **Layers** (left) | The layer tree, top layer first, with folders. **Tick** = visible. Thumbnails show the layer over a checkerboard. **Alpha** shows the layer's transparency, **Mask** its mask, with a tick to switch the mask on or off. Blend modes PawPaint can't do are shown in orange. |
| **3D model** tab | The model with the current channel composited live. Left-drag orbits, right/middle-drag pans, the wheel zooms, and a double-click resets the view. |
| **2D texture** tab | The flat texture. **2D view** switches between the full composite and the selected layer's color, alpha or mask. The wheel zooms, drag pans, and a double-click fits the image. |
| Toolbar | Pick the texture set and channel (Base Color, Roughness, Height, ...). Choose whether hidden layers are exported switched off or left out, and the normal map convention. |
| **Log** | Load info and every warning. |

Whatever you hide or unmask is what gets exported.

## Headless conversion

```bash
python3 -m pawbridge convert ~/exports/robot ~/exports/robot_pawpaint \
    --materials Robot_Body=Body,Robot_Head=Head --hide "Old decal" --skip-hidden
```

## What maps to what

| Painter PSD | PawPaint bundle |
|---|---|
| One PSD per channel (`_BaseColor`, `_Roughness`, `_Metallic`, `_Normal[_OpenGL/_DirectX]`, `_Height`, `_Emissive`, anything else becomes a custom channel) | One layer stack, each layer with a map per channel |
| Layer pixels and transparency | Paint layer map (its alpha = where it paints) |
| Layer mask | PawPaint layer mask |
| Folder | Folder (opacity and blend kept). A folder's mask is multiplied into the masks of the layers inside it. |
| Normal, Multiply, Screen, Overlay, Soft/Hard Light, Linear Dodge | The same mode (Linear Dodge becomes Add) |
| Other blend modes (Color Dodge, Darken, ...) | Normal, with a warning in the log and in the manifest notes |
| Height layers | Height channel with **Replace** (or **Add** for Linear Dodge) |
| Different blend/opacity per channel PSD | `channelOverrides` |
| UDIM files (`..._BaseColor.1002.psd`) | `tiles` |
| Over 4096 px | Scaled to 4096, PawPaint's limit |

## Limits

- Painter bakes generators, filters and smart materials into the pixels when it writes the PSD, so they arrive as plain paint, not editable procedural layers.
- The preview blends in 8-bit at up to 1024 px. Exports use full resolution, and height and scalar maps stay 16-bit when the PSD is.
- Adjustment layers, if any, are skipped with a warning.
- UDIM masks use tile 1001's mask.

## Tests

```bash
python3 tests/test_pawbridge.py ../pawpaint-plugin   # path optional
```

This builds Painter-style PSDs with a small spec-based PSD writer (`tests/psdwriter.py`) and a two-material GLB. It then checks:

- the merged layer tree;
- the preview against a hand-worked result, including after visibility and mask toggles;
- the exported bundle, rebuilt the way PawPaint blends it;
- the import through the real PawPaint Lua plugin, when its path is given.
