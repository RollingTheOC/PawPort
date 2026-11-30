# Substance 3D Painter `.spp` format (reverse-engineered notes)

These notes were worked out from one real project file saved by Painter (2026 build), with no Adobe documentation. Everything here is verified against that file. Other Painter versions may differ.

## Container: HDF5

`file` identifies an `.spp` as *Hierarchical Data Format (version 5)*. Every dataset is a flat `uint8` array holding an embedded file, and each one carries an `m3_x64_128` attribute (a 128-bit MurmurHash3 checksum).

| Dataset | Contents |
|---|---|
| `paint/document.bin` | **Layer stack** (Painter tagged binary, below) |
| `paint/scene.assbin` | **Mesh** (Assimp binary-dump variant, below) |
| `paint/default_material.bin`, `editor/*.ini`, `baking/baking.ini` | Settings, same tagged binary format |
| `editor/exporterv2.json` | Export settings, plain JSON |
| `resources/<sha1>.sbsar` | Substance procedurals (7-Zip archives) used by fills and brushes |
| `resources/<sha1>.image`, `texture-cache/*` | Bitmaps: Qt `QDataStream` header + LZ4 |
| `resources/.alg_meta/*` | Per-resource metadata (`QDataStream` `QVariantMap`) |
| `projectsettings.ini`, `texture-cache/header` | `QDataStream` maps |

## Painter tagged binary (`dd 2f 7c 1b`)

Little-endian. Header: magic `dd2f7c1b`, `u32 format`, `u32 version`, then the root value. Painter has written two formats:
- **Format 0** (version 0x50 in the samples it was worked out from): every value is tagged, as below.
- **Format 1** (newer Painter, version 0x5b in a late-2026 project): each class's field list is written once and values are untagged. See [Format 1](#format-1) below.

In format 0, each value is a **type byte** followed by its payload:

| Type | Payload |
|---|---|
| `0x01` | float32 |
| `0x02` / `0x03` / `0x04` | vec2 / vec3 / vec4 (float32) |
| `0x05` | int32 |
| `0x06` | ivec2 |
| `0x09` | int64 |
| `0x0a` | bool (1 byte) |
| `0x0b` | uint32 |
| `0x0c` | uint64 (uids, channel masks) |
| `0x0d` / `0x0e` | mat3 / mat4 (float32, column-major) |
| `0x0f` | uint64 bit set |
| `0x10` | string: `u32 len` + UTF-8 |
| `0x11`, `0x13` | list: `u32 end-offset`, `u32 count`, then `count` typed values |
| `0x12`, `0x14` | object: `u8 null-flag (0xFF = null)`, `u32 end-offset`, `u32 len` + class name, `u16 field count`, then fields `u32 len` + name, type byte, value |
| `0x15` | enum (int64) |

**End offsets are absolute file positions.** They make the format self-checking: the parser verifies every object and list ends where its header says. All 10 Painter-format files in the sample parse with zero mismatches.

### Format 1

The header goes on with `u32` root type (`0x12`) and `u32` number of class schemas. Values are written without type bytes. Their types come from the class schema:

| Type | Payload (where it differs from format 0) |
|---|---|
| `0x12`, `0x14` | object: `u32` absolute end offset (**0 = null**), `u32` schema index, field values in schema order. Schema index `0xFFFFFFFF` means a new schema follows first: `u32 len` + class name, `u32` field count, then per field `u32 len` + name and `u32` type. Schemas are numbered in the order they appear. |
| `0x13` | list of objects: `u32` count, then that many objects as above |
| `0x11` | array of same-class items (`perChannelBlending`, `additionalMaps`): `u32` count, then, if not empty, one schema index (or new schema) for all items, then each item's field values with no end offset |
| `0x09` | int32 (int64 in format 0) |
| `0x16` | 128-bit little-endian bit set: channel masks (`channelTypes`), which were `u64` in format 0 |
| others | as in format 0 (`0x0c` stays u64, bools 1 byte) |

A 51 MB document with 47 schemas and about 9 million values parses with every object ending at its stated offset.

Channels are numbered by **bit** in format 1 (`DataChannel.type`: 0 BaseColor, 1 Height, 4 Emissive, 7 Roughness, 13 Metallic, 22 Normal), where format 0 has the flag `1 << bit`. Masks (`channelTypes`) use the same bits in both. PawBridge converts format 1 numbers to flags after parsing.

Format 1 also adds fields (`DataChannel.backgroundColor`, `DataMaterialStack.shaderModel`, `DataActionPaint.strokes3D`, and others) and classes (`DataActionEraser`, `DataActionSmudge`, `DataSourceBitmap`). Erasers and smudges are their own actions rather than `DataActionPaint`.

### Document structure

```
DataDocument
  materials[]: DataMaterial            (one per texture set)
    sceneMaterialName, sceneMaterialUID, resolutionLog2 (ivec2)
    stacks[]: DataMaterialStack
      channels[]: DataChannel { type = channel bit flag, format }
      stack: DataStackLayers { items[] }     bottom layer first
        DataLayerColor  { label, enabled, actions, maskActions, maskEnabled, perChannelBlending[] }
        DataLayerGroup  { label, enabled, subStack: DataStackLayers, maskActions, ... }
```

Channel bit flags: 1 BaseColor, 2 Height, 8 Opacity, 16 Emissive, 128 Roughness, 8192 Metallic, 4194304 (2^22) Normal.

Layer content and masks are **action stacks** (`DataStackActions.items`):

| Action | What it is | Key fields |
|---|---|---|
| `DataActionFill` | Fill | `sources[]`: `DataSourceUniform {channelTypes, color (linear), opacity}` or `DataSourceProcedural {procedural.urlToSbsRes → resources/<sha1>.sbsar, tweaks}`; `projection`, `uvTransformation` |
| `DataActionPaint` | Brush strokes | `brush {brushSize, brushSizeSpace, ...}`, `sourceColor`, `sourceTransparent` (brush stamp, often a `.sbsar`), `strokes[]` |
| `DataStroke` | One stroke | `points[] {position (vec2), time}`, `pressure[]`, `viewMatrix`, `projectionMatrix`, `viewType`, `randomSeed` |
| `DataActionDecal` | Polygon Fill clicks | `hits[]`: `DataDecalHitPunctual {position, granularity, color (white adds / black removes), projViewInvMatrix}` or `DataDecalHitRect {position0, position1, ...}` |
| `DataActionGroup` | Nested group | `subStack`, `perChannelBlending[] {blendingMode, opacity, channelTypes}` |

Strokes painted in the 3D view store **screen-space** points plus that moment's camera. Turning them into texture pixels means replaying Painter's brush engine and projecting onto the mesh. For the sample file:
- Painter's matrices are column-major.
- Stroke Y is flipped: screen Y points up.

**Polygon fills** (`DataActionDecal`), checked against two projects by casting each click into the mesh (`pawbridge/spp/select.py`):
- `viewType` 1 (3D view): `position` is in `[0, 1]` screen space, x right, y up. `projViewInvMatrix` is the inverse projection × view, column-major. All 137 sampled clicks landed on the mesh, 135 on their own texture set. Every other reading missed most of them.
- `viewType` 0 (UV view): positions are UV coordinates, v up. A rectangle selects every triangle it overlaps.
- `granularity` 2 selects the UV island. 0 and 3 select finer pieces; selecting whole connected pieces didn't match the result.
- A hit's `color` white adds to the selection, black removes from it.

**Blend modes** (`DataBlending.blendingMode`), matched against cached results:

| Id | Mode | Evidence |
|---|---|---|
| 4 | Multiply | Hair × Shading at 32% opacity, multiplied in linear space, gives exactly the texture's 3rd most common colour |
| 8 | Screen | Over 9 candidate modes, only Screen explains the soft highlight gradients (227 colours, blends up to 100%) |
| 25 | Pass through | Every mask action group uses it |
| (none) | Normal | A layer without `perChannelBlending` |

Painter blends colours as **linear** values: fill colours are stored linear, and converted to sRGB they are exactly the cached result's most common colours.

## Texture cache: Painter's final result

`texture-cache/<sceneMaterialUID>/<stack hash>/<channel>` holds the following. `<channel>` is the channel flag for format 0 documents and the channel bit for format 1.
1. a `QDataStream` `QVariantMap` `{width, height, internalFormat (GL enum), bufferSize, compression: "lz4", version}`;
2. a `u32` compressed size;
3. an **LZ4 block**: the texture's pixels in **OpenGL row order, bottom row (v = 0) first**. Image files start at the top, so the rows must be flipped. In a second sample project (4096², 9 meshes), the unflipped roughness and height edges fell on UV island borders only at chance level (2.4–2.6%, against 2.7% of the texture being border). Flipped, 10.6–11.2% did.

The same folder holds a `list` dataset, and `texture-cache/header` is a `QDataStream` map (`version` 3, `version.minor` 2 in that sample).

In format 1 projects, `list` is one 16-byte big-endian channel bit per current entry. A project last saved by an older Painter keeps its flag-named entries next to the new bit-named ones, and the names overlap: `1` is BaseColor by flag but Height by bit. In the late-2026 sample, Hair's folder has `0` (current BaseColor) and `1` (the stale BaseColor, same size), and its `list` names only `0`. So PawBridge only reads entries that `list` names.

Normal maps are stored **encoded**, flat being (0.5, 0.5, 1), in `GL_RGBA16F` too. A detailed normal channel (format 1 sample) has x and y between 0.10 and 0.95 centred on 0.5, with no negative values. Texels no layer wrote are all zero, alpha included, and count as flat.

Sample formats:
- BaseColor: `GL_SRGB8_ALPHA8` (35907)
- Height: `GL_RG16F` (33327), with R as the height and 0 as flat
- Roughness: `GL_RG8` (33323), with R as the value

This is the exact composited channel, so PawBridge imports it as the "Painter result (exact)" layer. Painter only caches some channels. In the sample, Metallic and Normal weren't cached.

## Mesh: `scene.assbin`

Painter's variant of Assimp's binary dump (`ASSIMP.binary-dump.<date>`, version 1.7) has no chunk magic numbers. The stock Assimp loader rejects it.

Layout of each mesh:
```
u64 size (counted from the start of this field)
string name
u32 primitiveTypes, u32 materialIndex, u32 component flags
  (0x1 positions, 0x2 normals, 0x4 tangents+bitangents, 0x100<<n uv set n, 0x10000<<n colour set n)
[u32 n + n*vec3] positions, normals, tangents, bitangents
[u32 n + n*vec4] colours
[u32 ncomp + u32 n + n*vec3] uvs
u32 faceCount + faceCount * (u32 quadFlag, u32 3, 3 * u32 index)
u32 boneCount
```
The mesh list is `u32 count` followed by the meshes, right after the node tree. The sample's 9 meshes parse with every size field matching. Positions are already normalized by Painter; node metadata holds the original centre and radius.

The **material list** follows the meshes, in the same size-prefixed style:
```
u32 materialCount
per material:  u64 size (from the start of this field), u32 propertyCount, properties
per property:  u64 size, string key, u32 semantic, u32 index, u32 type, u32 dataLength, data
```
Painter writes three properties per material: `?mat.name` (type 3, a string: `u32` length, bytes, NUL), `$clr.diffuse` (type 1, 3 floats) and `$mat.uid` (type 5, 8 bytes). The uid, read as a little-endian `u64`, equals the texture set's `sceneMaterialUID` in `document.bin`.

A mesh's `materialIndex` points into this list, **not** into `document.bin`'s `materials[]`, and the two orders can differ. A two-texture-set sample lists `Body, Fur & Details` here but `Fur & Details, Body` in the document. So meshes are matched to texture sets by `$mat.uid`, then by name. Matched by position, every mesh in that sample got the other set's textures. The cached maps confirm the uid mapping: each set's Base Color edges follow its own meshes' UV borders at 3.8–4.6× chance, against about 1× for the other set's meshes.

## What can and can't be rebuilt without Painter

| Item | Status |
|---|---|
| Final channels (from the cache) | Exact |
| Mesh and UVs | Exact |
| Layer names, folders, enabled flags, fill colours, blend modes, mask structure | Exact |
| Polygon-fill selections | Replayed on the mesh (`select.py`) |
| Brush-stroke masks | Not replayed: needs Painter's brush engine, and brush stamps are `.sbsar` graphs |
| Procedural fills and masks (`.sbsar`) | Not replayed: needs Adobe's Substance engine |
| **Masks of fill layers, as they show** | **Solved** from the exact cached result (`rebuild.py`), whatever they were made of |

Masks don't have to be replayed for the layers to come across. A fill layer's values are exact, and so is the final result, so its mask can be solved for. Each distinct final value (a few thousand at 4K) is matched to the sets of fully-on layers that give it exactly. Polygon-fill selections break ties between same-coloured layers. Soft texels become one nearby state plus one or two layers partly on, with amounts fitted exactly, since the composite is affine in each mask.

The solve composites the way PawPaint does, not the way Painter does, so the bundle shows in PawPaint what Painter showed. The PawPaint side comes from its shaders (`composite.frag`) and from PawPaint's own exports of test bundles:
- Base Color is blended as sRGB values. Other colour channels (emission) are kept linear.
- A Normal folder passes its layers through. Each one blends onto what's below, with the folder's opacity multiplied into its own, so the stack solves as one flat list.
- A folder with a mode of its own blends its merged content over the whole texture. A Multiply folder turns everything outside its layers black. So a Painter folder's mode goes onto the layers inside it, and the folder is exported Normal.

On the two sample projects, 95–100% of texels came within 4/255 of Painter's result. PawPaint's own export of the larger one agreed (Base Color 96.9% and 94.7%, every other channel 100%). A layer's mask is only known where it shows: where the layers above cover it completely, it's empty.
