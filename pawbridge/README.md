# PawBridge (Linux and Windows)

A desktop app that turns **Substance 3D Painter projects (`.spp`)** and **layered PSD exports** into **PawPaint layer bundles**. It does the job of the `pawpaint_bridge.py` Painter plugin, but runs on its own, so it works on Linux (and Windows) without Painter. It shows your model and full layer stack, and lets you hide layers and masks before exporting.

![PawBridge](docs/screenshot.png)

## Opening `.spp` files directly

PawBridge reads Painter project files with no Painter install. The format was reverse-engineered; see [docs/SPP_FORMAT.md](docs/SPP_FORMAT.md).

```bash
python3 -m pawbridge --spp ~/projects/robot.spp            # open in the app
python3 -m pawbridge convert ~/projects/robot.spp ~/out     # write a PawPaint bundle and model.obj
```

What you get:
- **Painter's layers, rebuilt.** Each texture set's layer stack comes across as PawPaint **Fill** layers, like Painter's own fill layers. You get Painter's names, folders, fill colours and values per channel, blend modes (Normal, Multiply, Screen) and opacities. Every masked layer has its own 16-bit mask, so you can hide a layer or edit its mask in PawPaint. A Fill layer's colour is a small 8×8 image attached to it, so replacing that image recolours the layer.
- **Painter result (exact):** Painter's final, cached channels, pixel for pixel, as a hidden layer on top. Switch it on to compare.
- **The mesh**, written as `model.obj`. Its material names are the ones the bundle uses, so PawPaint matches them. Material names with spaces get underscores (`Eye Glass` becomes `Eye_Glass`), because OBJ readers split names on spaces.

### How the layers are rebuilt

Painter stores layers as *recipes*: a fill value per channel, and masks made of brush strokes, polygon-fill clicks and procedural `.sbsar` graphs that only Painter's engines can replay. The fill values are exact, and so is Painter's cached final result. So PawBridge works out the masks: at every texel, which layers (and how much of each) produce Painter's final value. It composites the layers the way PawPaint does (from PawPaint's own shaders), so they look in PawPaint the way the project looked in Painter. Painter's polygon fills are replayed on the mesh to tell apart layers of the same colour.

On real projects, the rebuilt layers composite to Painter's result to within 4/255 on 95–100% of texels. PawPaint's own export of an imported two-texture-set project confirms it. Each bundle's manifest notes the figure for its texture set, and so does the app's log. Where they differ, it's by a few steps along soft edges, because PawPaint mixes Base Color as sRGB values and Painter mixes it as linear ones.

Limits:
- A mask is rebuilt where its layer **shows**. Where a layer is completely covered by the ones above it, its mask is empty, so hiding an upper layer in PawPaint shows the layer below as far as it was visible. A layer switched off in Painter gets the mask its polygon fills select.
- Only **fill** layers are rebuilt. Paint layers, image fills and procedural fills are listed for reference only, and Painter's exact result keeps their look.
- PawPaint folders pass their layers straight through, like Painter's. A PawPaint folder with a blend mode, though, blends over the whole texture: a Multiply folder turns everything outside its layers black. So a Painter folder's blend mode goes onto the layers inside it, and the folder is exported Normal. The manifest notes this.
- When no layer of the stack covers a channel and Painter's value under the stack isn't what PawPaint starts with (often a custom channel), a **Painter base values** Fill layer at the bottom holds it.
- Masks take video memory in PawPaint: about 117 MB each at 4K. A mask that's all one value is written as an 8×8 image, which takes about 33 MB. Fill layers take no other video memory, and the hidden Painter result layer takes about 55 MB per channel. Importing both 4K texture sets of a sample project used about 2.8 GB. If PawPaint says an import needs more video memory than is free, the importer leaves out the Painter result layer. If it still doesn't fit, close other GPU-heavy programs or import one texture set at a time.
- Channels Painter didn't cache (often Metallic and Normal) can't be checked. Their layers keep their fill values and use the masks worked out from the other channels.
- It takes a while: about 35 s for two 4K texture sets.

Choose **Painter's final result only** in the export dialog, or `--flat` on the command line, for the old one-layer-per-texture-set export. If an `.spp` has no cache at all, open and save it once in Painter.

## Why PSDs as well?

Painter's **PSD export** writes one layered PSD per channel, with each layer's real pixels, including the parts hidden under other layers. Use it when you need every layer exactly as Painter painted it. You need Painter (on any OS) once to export the PSDs; everything after that runs on Linux.

## Install

**Ready-made builds** need nothing else installed:

- **Linux:** `PawBridge-<version>-x86_64.AppImage`. Make it executable (`chmod +x`, or the file's Properties), then run it. It works on any x86-64 distribution with glibc 2.31 or newer (Ubuntu 20.04+, Debian 11+, Fedora 32+, Arch), which covers everywhere PawPaint runs. If it says FUSE is missing, run it with `--appimage-extract-and-run`, or install `libfuse2`.
- **Windows:** `PawBridge-<version>.exe`. Double-click it. It's a single file that unpacks itself on start, so the first window takes a few seconds.

Both run the command line too: `./PawBridge-1.0.1-x86_64.AppImage convert MyProject.spp out_folder`, or `PawBridge-1.0.1.exe convert ...` in a terminal.

**PawPaint's importer** comes with the app: **Help > Install PawPaint Plugin...** copies `substance_import.lua` into PawPaint's `scripts` folder, which it finds in your Steam libraries. Then restart PawPaint and pick the script to run at startup if **Plugins > Substance Import...** isn't there yet.

**From source:**

```bash
sudo apt install libegl1 libgl1 libxkbcommon-x11-0 libxcb-cursor0   # Qt/OpenGL runtime (Debian/Ubuntu)
pip install -r requirements.txt        # or: pip install .
```

### Building the AppImage and the .exe

Both builds run on Linux and land in `pawbridge/dist/`:

```bash
sh packaging/build_appimage.sh    # needs Docker; builds in a Debian 11 container
sh packaging/build_windows.sh     # needs Wine; uses the official Windows Python, in pawbridge/build/wine
```

They use PyInstaller with [`packaging/pawbridge.spec`](packaging/pawbridge.spec) and the versions in [`packaging/requirements-build.txt`](packaging/requirements-build.txt). On Windows, run the spec directly (the commands are at the top of `build_windows.sh`). The GitHub Actions workflow `.github/workflows/build-pawbridge.yml` builds both on GitHub's own Ubuntu and Windows machines, and checks that the .exe converts a project. Run it from the Actions tab or by pushing a `v*` tag.

## Workflow

1. **In Substance Painter**: File > Export Textures. Set the file type to **PSD**, use a preset with separate maps (for example *PBR Metallic Roughness*, not packed ORM), and export.
   You get files like `Robot_Body_BaseColor.psd`, `Robot_Body_Roughness.psd`, `Robot_Body_Height.psd`.
2. **Export your model** as OBJ or GLB, with the same material names as your texture sets. FBX can't be read here; convert it in Blender.
3. **Run PawBridge**:
   ```bash
   python3 -m pawbridge                     # or just: pawbridge
   python3 -m pawbridge --psd ~/exports/robot --model ~/models/robot.glb
   ```
4. Click **Open a folder of PSD exports** (or drop the folder on the window), then **Open model**. Adjust the layers (see below).
5. Click **Export to PawPaint...** (Ctrl+E). In the export dialog, check the folder and the PawPaint material each texture set goes into, then click **Export**.
6. **In PawPaint**: open the model, then go to Plugins > Substance Import..., enter that folder, press Enter, and click Import. This uses `substance_import.lua` from [`pawpaint-plugin/`](../pawpaint-plugin/). The export's result window has the folder path and a Script Console command, both ready to copy.

## The window

| Area | What it shows |
|---|---|
| **Start page** | Buttons to open a `.spp` or a PSD folder. You can also drop a `.spp`, a PSD folder, a single PSD (its folder opens) or a model on the window at any time. |
| **Layers** (left) | The layer tree, top layer first, with folders. **Tick** = visible. Thumbnails show the layer over a checkerboard. **Alpha** shows the layer's transparency, **Mask** its mask, with a tick to switch the mask on or off. Blend modes PawPaint can't do are shown in orange. **Double-click** a layer to see it in the 2D tab. For a `.spp`, Painter's own layers are listed in gray, for reference. |
| **3D model** tab | The model with the current channel composited live. Left-drag orbits, right/middle-drag pans, the wheel zooms, and a double-click resets the view. **Lighting** switches the shading off to see the plain texture. |
| **2D texture** tab | The flat texture. **Show** switches between the full composite and the selected layer's color, alpha or mask. The wheel zooms, drag pans, and a double-click fits the image. |
| Toolbar | Open files, pick the texture set and channel (Base Color, Roughness, Height, ...), and **Export to PawPaint...**. |
| **Log** | Load info and every warning. |

Whatever you hide or unmask is what gets exported.

### The export dialog

| Setting | What it does |
|---|---|
| Output folder | Where the bundle goes. It starts next to the `.spp` or PSD folder, as `<name>_pawpaint`. |
| Texture sets | Untick a set to leave it out. **PawPaint material** is the material each set is imported into, so it must match the model you open in PawPaint. It's filled in from the model's materials when one is open. Double-click to change it. |
| Hidden layers | Export them switched off (you can turn them on in PawPaint) or leave them out. |
| Normal maps | The normal map convention: from the file names, OpenGL or DirectX. |
| Model | For a `.spp`, also write its mesh as `model.obj`. |
| Layers | For a `.spp`: Painter's layers, rebuilt (the default), or Painter's final result as one layer per texture set. |

The export can be cancelled. Afterwards, a window lists what was written, with any notes (for example, blend modes PawPaint doesn't have), and the next steps in PawPaint.

## Troubleshooting

- **The 3D view says it isn't available.** PawBridge needs OpenGL 3.3. The 2D view and the export work without it. On Wayland, PawBridge runs through XWayland and points PyOpenGL at GLX to match. To force a combination, set `QT_QPA_PLATFORM` (`xcb` or `wayland`) and `PYOPENGL_PLATFORM` (`glx` or `egl`).
- **A texture set doesn't land on the right material in PawPaint.** Its PawPaint material name in the export dialog must match a material in the model you opened in PawPaint. The importer also matches a texture set name that ends with a material name, such as `Robot_Body` for `Body`.

## Headless conversion

```bash
python3 -m pawbridge convert ~/exports/robot ~/exports/robot_pawpaint \
    --materials Robot_Body=Body,Robot_Head=Head --hide "Old decal" --skip-hidden
python3 -m pawbridge convert ~/projects/robot.spp ~/exports/robot_pawpaint --no-model
```

`--no-model` skips `model.obj` for a `.spp`. `--flat` exports a `.spp` as Painter's final result, one layer per texture set, instead of rebuilding its layers.

## What maps to what

| Painter PSD | PawPaint bundle |
|---|---|
| One PSD per channel (`_BaseColor`, `_Roughness`, `_Metallic`, `_Normal[_OpenGL/_DirectX]`, `_Height`, `_Emissive`; `_AO` and `_Mixed_AO` become a custom `ao` channel; anything else becomes a custom channel) | One layer stack, each layer with a map per channel |
| Packed maps (`_OcclusionRoughnessMetallic`, `_MaskMap`, ...) | Skipped, with a warning: PawPaint can't split them |
| PSDs of one texture set at different sizes | Scaled to the size of the set's first PSD |
| Layer pixels and transparency | Paint layer map (its alpha = where it paints) |
| Layer mask | PawPaint layer mask |
| Folder | Folder (opacity kept). A folder's mask is multiplied into the masks of the layers inside it. Its blend mode goes onto the layers inside it, since PawPaint folders pass their layers through (a PawPaint Multiply folder would blacken everything outside its layers). |
| Normal, Multiply, Screen, Overlay, Soft/Hard Light, Linear Dodge | The same mode (Linear Dodge becomes Add) |
| Other blend modes (Color Dodge, Darken, ...) | Normal, with a warning in the log and in the manifest notes |
| Height layers | Height channel with **Replace** (or **Add** for Linear Dodge) |
| Different blend/opacity per channel PSD | `channelOverrides` |
| UDIM files (`..._BaseColor.1002.psd`, or `..._1002_BaseColor.psd`) | `tiles` |
| Over 4096 px | Scaled to 4096, PawPaint's limit |
| Layer names over 256 bytes | Shortened to PawPaint's limit, without splitting a character |
| Texture sets whose names only differ in punctuation (`Robot Body`, `Robot_Body`) | Separate bundle folders (`Robot_Body`, `Robot_Body_2`) |

## Limits

- Painter bakes generators, filters and smart materials into the pixels when it writes the PSD, so they arrive as plain paint, not editable procedural layers.
- The preview blends in 8-bit at up to 1024 px. Exports use full resolution, and height maps stay 16-bit when the PSD is. PawPaint keeps 16 bits only for height and other signed channels, so other maps are written as 8-bit.
- Adjustment layers, if any, are skipped with a warning.
- UDIM masks use tile 1001's mask.

## Tests

```bash
python3 tests/test_pawbridge.py ../pawpaint-plugin   # path optional
python3 tests/test_gui.py                            # the window, without a screen
python3 tests/test_spp.py "../testFiles/Ragon clothing.spp"   # a real Painter file (.spp files aren't committed)
```

`test_spp.py` reads a real `.spp`. It checks that every Painter document parses, that the cached maps and meshes load, and that the maps line up with the model's UVs (their edges follow the UV island borders). That catches an upside-down texture cache, and meshes matched to the wrong texture set.

`test_pawbridge.py` builds Painter-style PSDs with a small spec-based PSD writer (`tests/psdwriter.py`), a two-material GLB and a synthetic `.spp` (`tests/sppwriter.py`, the reverse of the `.spp` readers). It then checks:

- the merged layer tree;
- the preview against a hand-worked result, including after visibility and mask toggles;
- the exported bundle, rebuilt the way PawPaint blends it;
- file-name, naming and size edge cases that once broke exports;
- the `.spp` path: channel kinds, cached maps written exactly, a valid `model.obj` whose material names match the bundles;
- the rebuilt `.spp` layers: the stack, masks against the ones the fixture was made with, and the bundle composited the way PawPaint does it (`tests/pawpaint_sim.py`) against Painter's result. A second fixture has a Multiply folder and a 50% folder;
- `pawpaint_sim` itself, against values PawPaint exported for small test bundles (folders, Multiply and Screen layers, Fill height);
- the import through the real PawPaint Lua plugin, when its path is given.

`test_gui.py` drives the window on Qt's offscreen platform: opening files, the layer tree, the export dialog, and exports of both kinds.
