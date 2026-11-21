using System;
using System.Collections.Generic;

namespace Cubuild
{
    /// <summary>
    /// Computes per-block light levels on a discrete 0..15 scale for a region of chunks.
    ///
    ///  - TWO light channels per cell: daylight (skylight) and emitted light (torches, glow).
    ///    The value used for rendering is the brighter of the two.
    ///  - Per-block LIGHT OPACITY drives attenuation (not a binary opaque bool): air lets light
    ///    through at a cost of 1, water costs 3, leaves 1, glass 0, opaque blocks fully block.
    ///  - A per-column HEIGHT MAP (topmost light-blocking block) decides which cells see the sky:
    ///    anything at or above it gets full daylight, everything below is lit by the flood.
    ///  - Propagation is a 6-direction breadth-first flood (light spreads upward too). A cell's
    ///    light = max over its 6 neighbours of (neighbourLight - thisCellOpacity), with the sky
    ///    column walk as the starting daylight source. Per-face flat sampling, no smooth lighting.
    /// </summary>
    public sealed class ChunkLighting
    {
        public const int MaxLight = 15;

        // Light spreads in ALL 6 axis directions (upward included).
        private static readonly (int dx, int dy, int dz)[] Dirs =
        {
            (1, 0, 0), (-1, 0, 0),
            (0, 1, 0), (0, -1, 0),
            (0, 0, 1), (0, 0, -1)
        };

        private readonly int minX;
        private readonly int minZ;
        private readonly int height;
        private readonly int dimX;
        private readonly int dimZ;
        private readonly bool isDeepLayer;
        private readonly bool hasSkyBoundary;
        private readonly int baseOriginY;
        private readonly int regionTopWorldY;
        private readonly byte[] deepTopSkyLight;
        private readonly byte[] opacity;   // per-cell light opacity (0..255)
        private readonly byte[] sky;       // per-cell sky light (0..15)
        private readonly byte[] block;     // per-cell block light (0..15)
        private readonly int[] heightMap;  // per column: topmost light-blocking cell (local Y)

        /// <summary>World Y of the region's origin. All chunks in a mesh region share a layer, so
        /// local light-index Y = worldY - OriginY.</summary>
        public int OriginY { get; }

        // Meshing runs on a small fixed set of worker threads and each builds at most one
        // ChunkLighting at a time, so the big scratch arrays (~590k cells for a 3x3-chunk region)
        // are pooled per thread instead of being reallocated (and GC'd) on every single remesh.
        [ThreadStatic] private static byte[]? _opacityPool;
        [ThreadStatic] private static byte[]? _skyPool;
        [ThreadStatic] private static byte[]? _blockPool;
        [ThreadStatic] private static int[]? _heightMapPool;
        [ThreadStatic] private static Queue<int>? _queuePool;

        public ChunkLighting(IReadOnlyDictionary<ChunkCoordinates, Chunk> chunks, int chunkSize, int chunkHeight)
        {
            if (chunks == null) throw new ArgumentNullException(nameof(chunks));

            int minChunkX = int.MaxValue, maxChunkX = int.MinValue;
            int minChunkZ = int.MaxValue, maxChunkZ = int.MinValue;
            int originY = 0, minY = int.MaxValue, maxY = int.MinValue;
            bool haveOrigin = false;
            foreach (var kv in chunks)
            {
                var c = kv.Key;
                if (c.X < minChunkX) minChunkX = c.X;
                if (c.X > maxChunkX) maxChunkX = c.X;
                if (c.Z < minChunkZ) minChunkZ = c.Z;
                if (c.Z > maxChunkZ) maxChunkZ = c.Z;
                if (!haveOrigin)
                {
                    originY = kv.Value.OriginY;
                    haveOrigin = true;
                }
                minY = Math.Min(minY, kv.Value.OriginY);
                maxY = Math.Max(maxY, kv.Value.OriginY + kv.Value.Height);
            }
            OriginY = originY;

            if (chunks.Count == 0)
            {
                minChunkX = maxChunkX = 0;
                minChunkZ = maxChunkZ = 0;
            }

            if (!haveOrigin) minY = maxY = originY;
            baseOriginY = minY;
            regionTopWorldY = maxY;
            height = Math.Max(1, maxY - minY);
            minX = minChunkX * chunkSize;
            minZ = minChunkZ * chunkSize;
            dimX = (maxChunkX - minChunkX + 1) * chunkSize;
            dimZ = (maxChunkZ - minChunkZ + 1) * chunkSize;
            isDeepLayer = OriginY == ChunkManager.DeepOriginY;
            // Ground's top is the ground/sky seam; sky sections can assume open sky above the
            // highest resident section because absent sections are generated empty. If an
            // adjacent resident section contains an island, the shared vertical lighting region
            // includes it and the column height map shades everything below it correctly.
            hasSkyBoundary = OriginY >= ChunkManager.SkyOriginY
                || OriginY == ChunkManager.GroundOriginY;
            deepTopSkyLight = isDeepLayer ? new byte[dimX * dimZ] : Array.Empty<byte>();

            int cells = dimX * height * dimZ;
            if (_opacityPool == null || _opacityPool.Length < cells)
            {
                _opacityPool = new byte[cells];
                _skyPool = new byte[cells];
                _blockPool = new byte[cells];
            }
            // The height map is sized by the XZ footprint only (no height term). It MUST be sized
            // independently of the byte-array pools: a short layer (deep=192) with a large XZ
            // region can have FEWER cells than a tall layer (ground=448) with a small region, so
            // the cells-based realloc would leave heightMap undersized -> IndexOutOfRange in
            // SeedSkyLight -> every deep-layer mesh fails -> the deep world vanishes.
            if (_heightMapPool == null || _heightMapPool.Length < dimX * dimZ)
            {
                _heightMapPool = new int[dimX * dimZ];
            }
            opacity = _opacityPool;
            sky = _skyPool!;
            block = _blockPool!;
            heightMap = _heightMapPool!;

            // Block light has actual point sources (torches, lava, etc.), unlike sky light.
            // The arrays are thread-pooled, and PropagateBlock scans for nonzero cells across
            // the whole chunk height; clearing only the active terrain band leaves old emitter
            // values outside that band able to seed phantom light at the lower/upper boundary.
            Array.Clear(block, 0, cells);

            // LAZY-BAND: with 448-tall chunks the region arrays are ~3M cells but only the terrain
            // band has blocks. Light can only travel MaxLight cells from a source, so everything
            // below the lowest solid and above the highest solid is either dark (below) or full
            // sky (above) - the flood fill only needs the occupied band +/- MaxLight.
            int regionTopSolidY = -1;
            int regionBottomSolidY = height - 1;
            {
                foreach (var kv in chunks)
                {
                    var c = kv.Value;
                    byte[] raw = c.RawBlocks;
                    for (int x = 0; x < chunkSize; x++)
                    {
                        for (int z = 0; z < chunkSize; z++)
                        {
                            int src = (x * c.Depth + z) * c.Height;
                            int yOffset = c.OriginY - baseOriginY;
                            for (int y = 0; y < c.Height; y++)
                            {
                                if (raw[src + y] != 0)
                                {
                                    int ry = yOffset + y;
                                    if (ry < regionBottomSolidY) regionBottomSolidY = ry;
                                    if (ry > regionTopSolidY) regionTopSolidY = ry;
                                }
                            }
                        }
                    }
                }
                if (regionTopSolidY < 0)
                {
                    regionTopSolidY = height - 1;
                    regionBottomSolidY = 0;
                }
            }

            // The flood can carry light at most MaxLight cells vertically beyond the band, but the
            // seed walk already lights everything above the height map to 15 - so only a small
            // margin above the top solid needs to be filled (sky margin) and nothing below the
            // bottom (no blocks, and canSeeSky is false below the height map).
            int bandLo = Math.Max(0, regionBottomSolidY - MaxLight);
            int bandHi = Math.Min(height - 1, regionTopSolidY + 1);

            // Clear ONLY the band, column by column. The arrays are column-major
            // (Index = (lx*dimZ + lz)*height + y), so the band is NOT contiguous - a single
            // Array.Clear over "bandCells" cells would hit the wrong cells and leave the real
            // band holding STALE pooled values from a previous remesh. Stale light then blocks
            // the flood fill (light[nidx] >= next) and shows as glitchy cave lighting.
            // Clearing per column is a handful of small clears and keeps the pools honest.
            if (bandLo <= bandHi)
            {
                int span = bandHi - bandLo + 1;
                for (int lx = 0; lx < dimX; lx++)
                {
                    for (int lz = 0; lz < dimZ; lz++)
                    {
                        int colBase = Index(lx, 0, lz) + bandLo;
                        Array.Clear(opacity, colBase, span);
                        Array.Clear(sky, colBase, span);
                        Array.Clear(block, colBase, span);
                    }
                }
            }

            var queue = _queuePool ??= new Queue<int>();
            queue.Clear();

            // Fill per-block light opacity + the per-column height map (topmost light-blocking
            // cell), straight from each chunk's raw block bytes, only within the band.
            Array.Fill(heightMap, -1);
            int fillTop = Math.Min(regionTopSolidY + 1, bandHi);
            foreach (var kv in chunks)
            {
                var c = kv.Value;
                byte[] raw = c.RawBlocks;
                byte[] rawMeta = c.RawMeta;
                int baseLX = kv.Key.X * chunkSize - minX;
                int baseLZ = kv.Key.Z * chunkSize - minZ;
                if (isDeepLayer)
                {
                    for (int x = 0; x < c.Width; x++)
                    {
                        for (int z = 0; z < c.Depth; z++)
                        {
                            deepTopSkyLight[(baseLX + x) * dimZ + baseLZ + z] = c.GetDeepTopSkyLight(x, z);
                        }
                    }
                }
                int yOffset = c.OriginY - baseOriginY;
                for (int x = 0; x < c.Width; x++)
                {
                    for (int z = 0; z < c.Depth; z++)
                    {
                        int src = (x * c.Depth + z) * c.Height;
                        int dst = Index(baseLX + x, 0, baseLZ + z);
                        int lxR = baseLX + x;
                        int lzR = baseLZ + z;
                        int hm = -1;
                        for (int localY = 0; localY < c.Height; localY++)
                        {
                            int y = yOffset + localY;
                            if (y < bandLo || y > fillTop) continue;
                            int id = raw[src + localY];
                            byte o = LightOpacity(id, rawMeta[src + localY]);
                            opacity[dst + y] = o;
                            if (o != 0 && y > hm) hm = y;
                            // Record block light emission (torches, glowstone, ...). Seeded into
                            // the queue AFTER the sky pass so the sky flood can't consume them.
                            // Shimmerrock stores its battery charge in the existing chunk meta
                            // byte. Its emitted level is therefore dynamic while all catalogued
                            // fixed emitters retain their data-driven value.
                            int em = id == _idShimmerrock
                                ? Math.Clamp((int)rawMeta[src + localY], 0, MaxLight)
                                : BlockRegistry.LightEmissionOf(id);
                            if (em > 0) block[dst + y] = (byte)Math.Min(MaxLight, em);
                        }
                        int hmIndex = lxR * dimZ + lzR;
                        if (hm > heightMap[hmIndex]) heightMap[hmIndex] = hm;
                    }
                }
            }

            SeedSkyLight(queue, bandLo, bandHi, fillTop);
            PropagateSky(queue);

            // Seed block-light emissions into a fresh queue AFTER the sky pass, then flood them.
            queue.Clear();
            for (int lx = 0; lx < dimX; lx++)
            {
                for (int lz = 0; lz < dimZ; lz++)
                {
                    int colBase = Index(lx, 0, lz);
                    for (int y = bandLo; y <= bandHi; y++)
                    {
                        int idx = colBase + y;
                        if (block[idx] > 0)
                        {
                            queue.Enqueue(idx);
                        }
                    }
                }
            }
            PropagateBlock(queue);
        }

        // y is the fastest-varying index so vertical columns are contiguous (matches Chunk's
        // internal layout, which makes the occupancy fill and sky-light seeding sequential).
        private int Index(int lx, int y, int lz)
        {
            return (lx * dimZ + lz) * height + y;
        }

        /// <summary>Light opacity for a block id. Air=0, water=3, leaves=1, glass=0,
        /// partial shapes=0, everything opaque=255. During propagation an opacity below 1 is
        /// treated as 1 (so light loses one level per air cell).</summary>
        private static readonly int _idWater = BlockRegistry.GetId("water");
        private static readonly int _idLeaves = BlockRegistry.GetId("leaves");
        private static readonly int _idShimmerrock = BlockRegistry.GetId("shimmerrock");

        private static byte LightOpacity(int id)
        {
            return LightOpacity(id, 0);
        }

        /// <summary>
        /// Per-cell light attenuation. Door panels are thin and glass-like, so light passes
        /// through them in either state; <paramref name="meta"/> is retained for this shared
        /// metadata-aware entry point.
        /// </summary>
        private static byte LightOpacity(int id, byte meta)
        {
            if (id == BlockRegistry.AirId) return 0;
            if (id == _idWater) return 3;
            if (id == _idLeaves) return 1;
            if (BlockRegistry.IsDoor(id)) return 0;
            if (!BlockRegistry.IsOpaque(id)) return 0;
            if (BlockRegistry.IsCross(id)) return 0;
            if (BlockRegistry.IsPartialShape(id)) return 0;
            if (BlockRegistry.IsTranslucent(id)) return 0;
            return 255;
        }

        // Daylight seeding is stable at full strength. Day/night is applied by a renderer uniform
        // to the sky-light channel, so a clock tick never causes every loaded chunk to remesh.
        private void SeedSkyLight(Queue<int> queue, int bandLo, int bandHi, int fillTop)
        {
            if (!hasSkyBoundary && !isDeepLayer) return;
            int startY = Math.Max(bandLo, Math.Min(fillTop + 1, bandHi));
            const byte skySeed = MaxLight;
            for (int lx = 0; lx < dimX; lx++)
            {
                for (int lz = 0; lz < dimZ; lz++)
                {
                    int hm = heightMap[lx * dimZ + lz]; // x-major, matches the fill
                    int colBase = Index(lx, 0, lz);
                    if (isDeepLayer)
                    {
                        // Deep is not an exposed world top. Start only with the actual sky-light
                        // level measured in the paired ground seam cell; an air opening with no
                        // arriving sky contributes nothing. Normal flood propagation then
                        // attenuates the light through deep-layer air as it does elsewhere.
                        byte source = deepTopSkyLight[lx * dimZ + lz];
                        int topIdx = colBase + height - 1;
                        if (source > 0 && opacity[topIdx] < 255)
                        {
                            sky[topIdx] = source;
                            queue.Enqueue(topIdx);
                        }
                        continue;
                    }

                    for (int y = startY; y >= bandLo; y--)
                    {
                        if (y > hm)
                        {
                            sky[colBase + y] = skySeed;
                            queue.Enqueue(colBase + y);
                        }
                        else
                        {
                            break;
                        }
                    }
                }
            }
        }

        // Daylight flood: a cell's raw light is max(neighbours) - thisCellOpacity (opacity clamped
        // to >= 1). 6 directions.
        private void PropagateSky(Queue<int> queue)
        {
            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                int level = sky[idx];
                if (level <= 1) continue;

                Decode(idx, out int lx, out int y, out int lz);
                byte next = (byte)(level - 1);

                foreach (var (dx, dy, dz) in Dirs)
                {
                    int nlx = lx + dx;
                    int ny = y + dy;
                    int nlz = lz + dz;
                    if (nlx < 0 || nlx >= dimX || nlz < 0 || nlz >= dimZ || ny < 0 || ny >= height) continue;

                    int nidx = Index(nlx, ny, nlz);
                    byte o = opacity[nidx];
                    if (o >= 255) continue;              // fully opaque: no light passes
                    byte att = o < 1 ? (byte)1 : o;      // air/glass cost 1, water 3, leaves 1
                    if (next < att) continue;            // not enough light left to enter
                    byte cand = (byte)(level - att);
                    if (cand > sky[nidx])
                    {
                        sky[nidx] = cand;
                        queue.Enqueue(nidx);
                    }
                }
            }
        }

        // Emitted-light (torch/glow) propagation: seeded from LightEmission blocks, then the same
        // 6-way max(neighbours) - thisCellOpacity flood (opacity clamped to >= 1, fully opaque
        // blocks stop it). Emitters themselves always shine.
        private void PropagateBlock(Queue<int> queue)
        {
            // Seed from light-emitting blocks in the band.
            for (int lx = 0; lx < dimX; lx++)
            {
                for (int lz = 0; lz < dimZ; lz++)
                {
                    int colBase = Index(lx, 0, lz);
                    for (int y = 0; y < height; y++)
                    {
                        // We don't store block ids here; only block-light emission matters.
                        // Block light is emitted by blocks in the region - but this region
                        // lighting pass only has opacity, not ids. Emission is 0 for all blocks
                        // until LightEmission is used, so the loop body stays a no-op seed.
                        int idx = colBase + y;
                        if (block[idx] > 0)
                        {
                            queue.Enqueue(idx);
                        }
                    }
                }
            }

            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                int level = block[idx];
                if (level <= 1) continue;

                Decode(idx, out int lx, out int y, out int lz);
                foreach (var (dx, dy, dz) in Dirs)
                {
                    int nlx = lx + dx;
                    int ny = y + dy;
                    int nlz = lz + dz;
                    if (nlx < 0 || nlx >= dimX || nlz < 0 || nlz >= dimZ || ny < 0 || ny >= height) continue;

                    int nidx = Index(nlx, ny, nlz);
                    byte o = opacity[nidx];
                    if (o >= 255) continue;
                    byte att = o < 1 ? (byte)1 : o;
                    if (level - 1 < att) continue;
                    byte cand = (byte)(level - att);
                    if (cand > block[nidx])
                    {
                        block[nidx] = cand;
                        queue.Enqueue(nidx);
                    }
                }
            }
        }

        private void Decode(int idx, out int lx, out int y, out int lz)
        {
            y = idx % height;
            int t = idx / height;
            lz = t % dimZ;
            lx = t / dimZ;
        }

        /// <summary>
        /// Combined light level (0..15) at the given world coordinates: max(daylight, emitted).
        /// Cells outside the computed region return full sky light if above the region's terrain,
        /// else 0.
        /// </summary>
        public int GetLight(int worldX, int y, int worldZ)
        {
            int s = GetSkyLight(worldX, y, worldZ);
            int b = GetBlockLight(worldX, y, worldZ);
            return s > b ? s : b;
        }

        /// <summary>Sky-light channel (0..15). Above the computed region assumes open sky;
        /// below it is dark so the lower boundary cannot invent daylight.</summary>
        public int GetSkyLight(int worldX, int y, int worldZ)
        {
            int lx = worldX - minX;
            int lz = worldZ - minZ;
            int worldY = OriginY + y;
            int ry = worldY - baseOriginY;
            // Outside the vertical region is directional: above its top can see open sky,
            // but below its bottom must not become an imaginary daylight source. In the
            // layered world this lower sample is often the face just beyond a chunk/layer's
            // bottom boundary; returning MaxLight there made unsupported lower faces glow.
            if (worldY < ChunkManager.DeepOriginY) return 0;
            if (worldY >= regionTopWorldY)
            {
                if (OriginY == ChunkManager.GroundOriginY && worldY >= ChunkManager.GroundOriginY + ChunkManager.GroundHeight)
                    return MaxLight;
                if (worldY >= ChunkManager.SkyOriginY + ChunkManager.SkyHeight) return MaxLight;
            }
            if (lx < 0 || lx >= dimX || lz < 0 || lz >= dimZ)
                return worldY >= regionTopWorldY ? MaxLight : 0;
            if (ry < 0 || ry >= height) return 0;
            return sky[Index(lx, ry, lz)];
        }

        /// <summary>Emitted/block-light channel (0..15). Outside the computed region, assume dark.</summary>
        public int GetBlockLight(int worldX, int y, int worldZ)
        {
            int lx = worldX - minX;
            int lz = worldZ - minZ;
            int ry = OriginY + y - baseOriginY;
            if (lx < 0 || lx >= dimX || lz < 0 || lz >= dimZ || ry < 0 || ry >= height)
            {
                return 0;
            }
            return block[Index(lx, ry, lz)];
        }

        /// <summary>
        /// Maps a light level to a brightness multiplier. The curve is a smooth power law
        /// with a shallow low-end so dark caves read as genuinely dark while near-full light is
        /// bright: brightness = (light/15)^1.4 with a slight knee lifted by 0.04*light/15 so level
        /// 1 isn't pure black. Level 15 = 1.0, level 0 = 0.0 (deep caves are pitch black).
        ///
        /// When <see cref="Fullbright"/> is set (F6 debug/peek mode), every light level maps to
        /// 1.0 so the whole world renders as if fully lit - lets you see into the pitch-black
        /// deep without torches. Terrain meshes retain raw light channels and the renderer applies
        /// the matching fullbright override.
        /// </summary>
        public static bool Fullbright { get; set; }

        public static float Brightness(int lightLevel)
            => Brightness((float)lightLevel);

        /// <summary>Brightness curve evaluated continuously for the renderer's smooth day/night uniform.</summary>
        public static float Brightness(float lightLevel)
        {
            if (Fullbright) return 1.0f;
            float clamped = Math.Clamp(lightLevel, 0f, MaxLight);
            float t = clamped / MaxLight;
            // Power curve + a small linear knee: brighter near the top, dark near the bottom.
            return t * t * t * 0.55f + t * 0.45f;
        }

        /// <summary>
        /// Mob/entity brightness: a gentler falloff than the terrain curve so mobs don't go
        /// pitch-black in moderate shadow, with a small floor so they're dimly visible even in
        /// total darkness.
        /// </summary>
        public static float MobBrightness(int lightLevel)
        {
            if (Fullbright) return 1.0f;
            int clamped = Math.Clamp(lightLevel, 0, MaxLight);
            float t = clamped / (float)MaxLight;
            return t * t * 0.42f + t * 0.50f + 0.08f;
        }
    }
}
