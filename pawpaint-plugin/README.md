# Substance Painter → PawPaint importer

Brings Adobe Substance 3D Painter work into PawPaint, keeping the layer stack where possible.

## Why there are two parts

PawPaint's Lua runs in a sandbox. It only has the `string`, `math` and `table` libraries, with **no `io`**. A script can only read JSON (`pp.json.readFile`) and images (through `pp.import`). A `.spp` file is a binary, undocumented Adobe format, so no PawPaint script can open one directly.

So the work is split between the two apps:

| Part | Runs in | Does |
|---|---|---|
| `substance_painter/plugins/pawpaint_bridge.py` | Substance 3D Painter (Python) | Exports the open `.spp` as PawPaint **layer bundles** (`manifest.json` plus PNG maps) |
| `pawpaint/scripts/substance_import.lua` | PawPaint (Lua 5.4) | Imports those bundles, or a folder of plain Substance texture exports, through `pp.import.layers` |

You can also skip the bridge. The Lua plugin then imports ordinary Substance texture exports (`Mesh_TextureSet_BaseColor.png` and so on) as one flattened paint layer per material.

## Install

**PawPaint**
1. Copy `pawpaint/scripts/substance_import.lua` into PawPaint's `scripts` folder. On Steam, find it with right-click > Manage > Browse local files.
2. Add one line to `scripts/autoload.lua`, using your own full path:
   ```lua
   dofile("C:/Program Files (x86)/Steam/steamapps/common/PawPaint/scripts/substance_import.lua")
   ```
3. Restart PawPaint. The plugin appears as **Plugins > Substance Import...**.

Scripting needs the full version of PawPaint, not the demo.

**Substance 3D Painter** (only needed for the layered import)
1. Copy `substance_painter/plugins/pawpaint_bridge.py` into `Documents/Adobe/Adobe Substance 3D Painter/python/plugins/`.
2. In Painter, open **Python > Reload Plugins Folder**, then tick **pawpaint_bridge**.
3. Use **File > Export to PawPaint...**.

## Use

1. In Painter, run **File > Export to PawPaint...** and pick an output folder and a mode:
   - **Layers**: every layer becomes its own PawPaint paint layer. It keeps the layer's name, folder structure, visibility, opacity, blend mode and per-channel blend and opacity. Needs `numpy` in Painter's Python.
   - **Flattened**: one paint layer per texture set. Fast and needs nothing extra.
2. In PawPaint, open the same model (with the same material names as your texture sets), then open **Plugins > Substance Import...**.
3. Type the folder path, **press Enter** (PawPaint text fields only save on Enter), and click **Import**.

From the Script Console (F2) you can also run:
```lua
SubstanceImport.import("C:/exports/robot_pawpaint")
SubstanceImport.import("C:/exports/robot_textures", { prefix = "Robot", material = 0, normalConvention = "directx" })
```

Texture sets are matched to PawPaint materials by name, ignoring case and punctuation. A texture set whose name ends with a material's name after a separator also matches it: `Robot_Body` goes into `Body`. To import everything into one material instead, choose that material in **Target material**.

PawPaint refuses an import that needs more video memory than the graphics card has free. When it would, the importer first leaves out layers a bundle marks as optional (PawBridge's hidden **Painter result (exact)** layer) and says so in the console, instead of losing the whole texture set.

## How the layered export works

Painter's API can't export one layer's alpha, so the bridge recovers it with *difference matting*. For each layer, it hides everything except that layer and the folders it sits in, forces the layer to Normal blending at 100%, and exports it twice: once over a temporary black fill and once over a white one.

```
black pass  A = c·a
white pass  B = c·a + (1 − a)
⇒ a = 1 − (B − A),   c = A / a
```

The alpha recovered this way already includes the layer's masks, generators, filters and anchors, and PawPaint uses each map's alpha as "where this layer paints". The original blend mode and opacity are then set on the PawPaint layer. Height is stored as an offset from flat (mid gray) and blended with **Add**. Normals get alpha wherever the layer changes them.

Afterwards, every visibility, blend and opacity change is undone, and the temporary fill is deleted.

## Limitations

- **Blend modes**: Painter has about 30, PawPaint has 7. Normal, Multiply, Linear Dodge (Add), Screen, Overlay, Soft Light and Hard Light map directly. Anything else falls back to Normal and is listed in the export notes and the console.
- **Masks** are baked into each layer's alpha. They don't become editable PawPaint masks.
- **Folder masks** are baked into the layers inside the folder. Folder opacity is kept on the folder.
- **Folder blend modes** go onto the layers inside the folder, which keep their own mode if they have one. PawPaint folders pass their layers straight through. A PawPaint folder with a mode of its own blends over the whole texture: a Multiply folder turns everything outside its layers black.
- **Normals** in layer mode are approximate where several layers overlap.
- **Base color matting** assumes Painter blends on stored sRGB values. If you see dark halos on soft edges, set `BASECOLOR_LINEAR_BLEND = True` in the bridge.
- **Speed**: layer mode does 2 Painter exports per layer, so big stacks take a few minutes.
- **Packed maps** (Unreal `OcclusionRoughnessMetallic`, Unity `MaskMap`, and similar) can't be split in Lua. Export with **PBR Metallic Roughness**, or use the bridge.
- **Resolution**: maps above 4096 are clamped, because that's PawPaint's limit. EXR isn't supported by PawPaint.
- **Material layering** (multiple stacks per texture set): only the default stack is exported.
- **File checks**: PawPaint has no "file exists" function, so the Lua plugin checks for files with `loadfile`, which compiles but never runs them. If a future PawPaint build restricts `loadfile`, plain-texture scanning will stop finding files. Bridge imports are mostly unaffected.

## Tests

The tests run without either app. `tests/fake_sp.py` is a stand-in for Painter's API that composites a real layer tree. `tests/test_lua.py` runs the Lua plugin in real Lua 5.4 against a mock `pp` and checks every spec against PawPaint's documented rules for refusing a spec.

```bash
pip install numpy pillow lupa
python3 tests/test_bridge.py /tmp/ppb_out
python3 tests/test_lua.py /tmp/ppb_out
```
