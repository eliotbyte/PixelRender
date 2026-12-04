# Pixel Render

Stable pixel-art rendering for 3D scenes with a **perspective** camera in Unity URP (6000.6+).

The scene is drawn with chunky square "pixels" (cells of `Cell Pixels` screen pixels at 720p, integer size) at
**full screen resolution**. Cells are glued to the world, so they don't shimmer or crawl when the camera moves,
and only whole square cells are ever drawn — no cut pixels along polygon seams or silhouettes.

> Work in progress. The API, settings and shaders will change.

## Usage

1. Add `PixelRenderManager` to the main camera.
2. Put objects on layer **30** (`PixelRenderManager.Layer`) and give them a material with the
   `EliotByte/PixelRender/Source` shader (checker mode or up to 4 texture layers blended by UV1 weights).
3. Shadows: add a Universal Renderer to every URP asset's renderer list whose Opaque, Transparent and Prepass
   Layer Masks are only layer 30 (no features needed). The manager finds it and renders the source camera with it,
   culling everything the main camera sees, so both cameras build the same shadow map. Without it the source
   camera sees only layer 30: shadows from other layers (trees on Default) land only on the edge quads, and the
   shadow turns into a mesh of triangle edges. In this project: `Game/Configs/Rendering/URP-PixelSource-Renderer`.

## How it works

- **Source pass.** A hidden camera renders layer 30 into a float buffer: colour evaluated at the **centre of the
  cell** (own triangle plane), normal, depth and tile id.
- **Tiles (stable regions).** World is split into `Tile Size` × `Tile Size` m tiles (XZ). Each tile has its own
  baked grid (the "world → screen" matrix of the frame it was baked). A tile is re-baked only when its cells got
  distorted on screen by more than `Bake Max Error` pixels — near tiles often, far tiles rarely. Neighbouring tiles
  close to the limit are re-baked together (`Bake Group`) so they share one grid.
- **Edge quads.** A compute pass walks every triangle edge in the tile's bake grid and finds the cells the edge
  cuts. Each such cell is drawn as a whole quad by its owner triangle, before the resolve pass — this glues polygon
  seams and gives the stepped silhouette.
- **Pixel mips.** Textures marked via *Assets → Pixel Render → Pixel Mips → Enable* get their mip chain rebaked on
  import (`PixelMipBaker`): every texel of a mip is one of the real source pixels, chosen per 2×2 block from the
  previous level — the most typical one, unless a contrasting line (mortar, outline) runs through the block. No
  blur, no new colours. `PixelMipCascades` on the camera picks the level by screen footprint (mode *Screen*): texels
  of level 0 per cell = texture density (texels/m) × distance × cell size in the world at 1 m; each distance cascade
  sets how many texels per cell to keep (1 = texel ≈ cell). The result follows cell size, resolution, FOV and every
  texture's own density: a house, a tree and the terrain at one distance get texels of the same on-screen size, and
  plain rendering without pixelation gets finer mips by itself. Mode *World Density* is the old rule (a target world
  density per cascade), correct for one cell size only.
  Without the component shaders fall back to texel skipping by cell size.
- **Resolve.** A full-screen quad picks, for every screen pixel, the cell it belongs to and outputs its colour.

Static objects take part in tiles and edge quads (their triangles are gathered on the CPU once). Moving objects
(with a `Rigidbody`) are drawn by the source and resolve passes only.

## Lighting: vertex mode and virtual lights

`Shaders/PixelRenderLighting.hlsl` holds the lighting of every PixelRender shader (Source, edge quads, and copies such as
the sandbox `HouseOpeningsPixel`): main light × N·L (+ per-cell shadow), ambient SH, URP additional lights and
**virtual lights** — plain data in a global buffer, not Unity `Light`s: no shadows, no draw calls.

- `PixelRenderVirtualLights.Upload(lights, count)` — up to 256 `PixelVirtualLight`s (position, range, linear colour,
  soft radius, emission lobe axis/exponent). Falloff (1 − d/R)², receiver cosine of a soft sphere
  `(n·Δ + r)/(|Δ| + r)`, emission `max(0, axis·dir)^lobe` (0 = omni, 1 = Lambert).
- `PixelRenderVirtualLights.Configure(mode, softRadius, intensity)` — `PixelLightingMode.PerPixel` (lighting at each
  cell centre, as before) or `PixelLightingMode.Vertex` (Gouraud, PS1-style: lighting in vertices, interpolated over the
  triangle; the sun shadow stays per cell and only dims the sun term).
- Edge quads must match the source raster, so in vertex mode a quad evaluates the three vertices of its triangle
  (global `_PixelRenderTriangles`, which now also carries vertex normals) and interpolates to the cell centre.

The package only renders virtual lights; generating them (bounces etc.) is up to the game.

## Texture bundles (PS1-style texture baking)

Source textures stay in any resolution and are never modified. A **Texture Bundle**
(*Create → Pixel Render → Texture Bundle*, or a subclass) lists entries: source, optional mask, size and bake settings;
the packer bakes every entry and builds an atlas.

1. Drop textures (or a folder) onto the bundle inspector. Id = file name; a file next to it with a `_glass` / `_mask`
   suffix becomes the mask.
2. Size: metres × bundle texel density, pixels, or a fraction of the source.
3. Bake settings (bundle defaults or per entry): resample *Smart* (every output pixel is a real source pixel — the
   most typical one in its block or a contrasting line; no blur), *Nearest* or *Box*; colour 24-bit, 15-bit (5:5:5,
   PS1 direct), 256 / 16 colour palette (PS1 CLUT, own palette per texture, 15-bit palette colours) or a custom count;
   PS1 4×4 ordered dithering; alpha cutout; brightness / contrast / saturation. Each entry shows a source → result
   preview with its palette.
4. The atlas repacks automatically (Auto Pack) when settings or sources change; *Tools → Pixel Render → Texture
   Bundles* or the Pack button does it manually. Output: `<name>.png` and `<name>_Mask.png` (mask uses the same pixels as
   colour), imported Point / Clamp / uncompressed with pixel mips. Code looks entries up by id: `bundle.Find(id).Rect`.

Bundle kinds: **Atlas** (non-tiling: windows, signs, props), **Separate** (each entry its own repeating `<id>.png`) and
**Tiled atlas** — tiling textures in one atlas: each entry sits in a power-of-two block aligned to its size, filled
with its own repeat, so mips never mix entries. The `Source` shader with *Atlas Tiles* on tiles the surface inside the
entry whose rect (x, y, w, h in atlas UV) comes in vertex UV1 — one material for every surface of a mesh.
Alternatively, with *Atlas Layers* the rect of each layer is a material property (`_LayerRect0..3`): add **bindings**
(material, layer, entry id) to the bundle and the packer writes the atlas and rects into those materials after every pack —
meshes with ordinary UVs (roads, terrain) use the atlas unchanged.

## Diagnostics

`Editor/Diagnostics/PixelStabilityProbe` measures stability in the open scene: the camera follows a scripted path, every frame
is rendered three times with the same bake (colour, cell id, pixel source), and the report counts cells that changed colour
without a rebake ("not frozen"), pixels re-pixelated by rebakes ("new cells"), owner flicker A→B→A, two-colour cells and
1–2 px slivers, plus a heat map and an optional zoomed strip of the worst spot. Run from bash:

    Tools~/probe.sh [--recompile] "a; b EdgePlaneCorners=0 | path=dolly frames=60 speed=4 [noshadows] [faces] [strip]"

Variants separated by `;` run in one editor call, so the scene does not tick between them (compare A/B only this way).
Reports go to `PixelRenderProbe/<label>.txt` in the project root.

## Demo

`Demo/Scenes/PixelRender.unity` — ball, columns and 1000 capsules falling from the sky (instanced, one draw call
per material). `Demo/Scenes/PixelRenderTerrain.unity` — low-poly textured terrain with a capsule rain over it.
Scenes are (re)created from Tools → Pixel Render.

## Legacy

The previous implementation is in `Legacy/` (namespace `EliotByte.PixelRender.Legacy`, layer 31, shaders
`EliotByte/PixelRender/Legacy/*`) with its own demo scenes.
