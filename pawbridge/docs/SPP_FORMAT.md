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

Little-endian. Header: magic `dd2f7c1b`, `u32 0`, `u32 version (0x50)`, then one value.

Each value is a **type byte** followed by its payload:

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
- Polygon-fill hits use `inverse(transpose(projViewInvMatrix))` with Y unflipped.
- `granularity` 2 selects a UV island.

## Texture cache: Painter's final result

`texture-cache/<sceneMaterialUID>/<stack hash>/<channel flag>` holds:
1. a `QDataStream` `QVariantMap` `{width, height, internalFormat (GL enum), bufferSize, compression: "lz4", version}`;
2. a `u32` compressed size;
3. an **LZ4 block**.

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

## What can and can't be rebuilt without Painter

| Item | Status |
|---|---|
| Final channels (from the cache) | Exact |
| Mesh and UVs | Exact |
| Layer names, folders, enabled flags, fill colours, mask structure | Exact |
| Polygon-fill masks | Reproducible from the mesh. Conventions mostly worked out; not shipped yet. |
| Brush-stroke masks | Approximate. Needs a projection-painting re-implementation, and custom brush stamps are `.sbsar` graphs. |
| Procedural fills and masks (`.sbsar`) | Not reproducible: needs Adobe's Substance engine |
