using System;
using System.Numerics;
using Veldrid;

namespace Cubuild.Renderer
{
    public sealed partial class VeldridRenderer
    {
        // Local voxel snapshot used by the mirror raymarcher. 64^3 covers a generous room
        // around the player; rays outside it fade to sky/fog instead of hitting geometry.
        internal const int MirrorVolumeSize = 64;
        private const int MirrorVolumeHalf = MirrorVolumeSize / 2;
        // Coarse occupancy grid: one byte per 4x4x4 brick. Mirrors skip a whole empty brick in
        // a single fetch instead of walking its 64 air cells one at a time, which is where most
        // of the per-pixel cost came from (and why many panes tanked the framerate).
        internal const int MirrorBrickSize = 4;
        internal const int MirrorBrickGrid = MirrorVolumeSize / MirrorBrickSize;

        private Texture? _mirrorVolumeTexture;
        private TextureView? _mirrorVolumeView;
        private Texture? _mirrorBrickTexture;
        private TextureView? _mirrorBrickView;
        private Texture? _mirrorPaletteTexture;
        private TextureView? _mirrorPaletteView;
        private readonly byte[] _mirrorVolume = new byte[MirrorVolumeSize * MirrorVolumeSize * MirrorVolumeSize];
        private readonly byte[] _mirrorBricks = new byte[MirrorBrickGrid * MirrorBrickGrid * MirrorBrickGrid];
        private int _mirrorVolumeOriginX;
        private int _mirrorVolumeOriginY;
        private int _mirrorVolumeOriginZ;
        private int _mirrorVolumeCenterX = int.MinValue;
        private int _mirrorVolumeCenterY = int.MinValue;
        private int _mirrorVolumeCenterZ = int.MinValue;
        private bool _mirrorPaletteBuilt;
        private readonly float[] _mirrorFaceMatrices = new float[24]; // legacy uniform staging kept for compatibility
        // Drives the Disco Block's colour cycling. Independent of the camera so the pane keeps
        // drifting through hues while the player stands still.
        private readonly System.Diagnostics.Stopwatch _mirrorColorClock = System.Diagnostics.Stopwatch.StartNew();
        // Random walk state for the virtual eye the pane reflects from. Handing the CPU a fresh
        // random target every second or so gives motion that reads as random rather than as the
        // gentle sines it replaced, and it runs whether or not the camera is moving.
        private readonly Random _mirrorWanderRandom = new();
        private Vector3 _mirrorWanderPos;
        private Vector3 _mirrorWanderTarget;
        private long _mirrorWanderTicks = -1;
        private float _mirrorWanderRetargetIn;

        private void EnsureMirrorRaymarchResources(ResourceFactory factory)
        {
            if (_mirrorVolumeTexture == null)
            {
                _mirrorVolumeTexture = factory.CreateTexture(TextureDescription.Texture3D(
                    MirrorVolumeSize, MirrorVolumeSize, MirrorVolumeSize, 1,
                    PixelFormat.R8_UInt, TextureUsage.Sampled));
                _mirrorVolumeView = factory.CreateTextureView(_mirrorVolumeTexture);
            }

            if (_mirrorBrickTexture == null)
            {
                _mirrorBrickTexture = factory.CreateTexture(TextureDescription.Texture3D(
                    MirrorBrickGrid, MirrorBrickGrid, MirrorBrickGrid, 1,
                    PixelFormat.R8_UInt, TextureUsage.Sampled));
                _mirrorBrickView = factory.CreateTextureView(_mirrorBrickTexture);
            }

            if (_mirrorPaletteTexture == null)
            {
                _mirrorPaletteTexture = factory.CreateTexture(TextureDescription.Texture2D(
                    256, 3, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
                _mirrorPaletteView = factory.CreateTextureView(_mirrorPaletteTexture);
            }

            if (!_mirrorPaletteBuilt)
                BuildMirrorPalette();
        }

        // Palette layout: one RGBA texel per (block id, face kind). rgba = tile x/y/w/h in
        // atlas texels. A zero width marks a cell the raymarcher should pass through
        // (air, water, glass, custom-atlas content), so reflections only hit solid terrain.
        private void BuildMirrorPalette()
        {
            if (_mirrorPaletteTexture == null || BlockRegistry.Count == 0) return;
            var pixels = new byte[256 * 3 * 4];
            int count = BlockRegistry.Count;
            var top = new Point3D(0, 1, 0);
            var side = new Point3D(1, 0, 0);
            var bottom = new Point3D(0, -1, 0);
            for (int id = 1; id < Math.Min(count, 256); id++)
            {
                if (!BlockRegistry.IsOpaque(id)) continue;
                for (int kind = 0; kind < 3; kind++)
                {
                    var normal = kind == 0 ? top : (kind == 1 ? side : bottom);
                    if (BlockRegistry.FaceAtlasPage(id, normal) != 0) continue;
                    var tile = BlockRegistry.FaceTexture(id, normal);
                    int offset = ((kind * 256) + id) * 4;
                    pixels[offset + 0] = (byte)Math.Clamp(tile.X, 0, 255);
                    pixels[offset + 1] = (byte)Math.Clamp(tile.Y, 0, 255);
                    pixels[offset + 2] = (byte)Math.Clamp(tile.Width, 0, 255);
                    pixels[offset + 3] = (byte)Math.Clamp(tile.Height, 0, 255);
                }
            }
            _gd.UpdateTexture(_mirrorPaletteTexture, pixels, 0, 0, 0, 256, 3, 1, 0, 0);
            _mirrorPaletteBuilt = true;
        }

        private void UpdateMirrorVolume()
        {
            if (_chunkManager == null || !_cameraPosition.HasValue || _mirrorVolumeTexture == null)
                return;

            int centerX = (int)Math.Floor(_cameraPosition.Value.X);
            int centerY = (int)Math.Floor(_cameraPosition.Value.Y);
            int centerZ = (int)Math.Floor(_cameraPosition.Value.Z);
            // Rebuild only after moving a few blocks; each rebuild is 262k chunk lookups, so
            // doing it every frame would be wasteful for a reflection that barely changes.
            if (Math.Abs(centerX - _mirrorVolumeCenterX) <= 4
                && Math.Abs(centerY - _mirrorVolumeCenterY) <= 4
                && Math.Abs(centerZ - _mirrorVolumeCenterZ) <= 4)
                return;

            _mirrorVolumeCenterX = centerX;
            _mirrorVolumeCenterY = centerY;
            _mirrorVolumeCenterZ = centerZ;
            _mirrorVolumeOriginX = centerX - MirrorVolumeHalf;
            _mirrorVolumeOriginY = centerY - MirrorVolumeHalf;
            _mirrorVolumeOriginZ = centerZ - MirrorVolumeHalf;

            Array.Clear(_mirrorBricks);
            int write = 0;
            for (int z = 0; z < MirrorVolumeSize; z++)
            {
                int wz = _mirrorVolumeOriginZ + z;
                int bz = (z / MirrorBrickSize) * MirrorBrickGrid * MirrorBrickGrid;
                for (int y = 0; y < MirrorVolumeSize; y++)
                {
                    int wy = _mirrorVolumeOriginY + y;
                    int by = (y / MirrorBrickSize) * MirrorBrickGrid;
                    for (int x = 0; x < MirrorVolumeSize; x++)
                    {
                        int wx = _mirrorVolumeOriginX + x;
                        byte id = 0;
                        if (_chunkManager.TryGetLoadedBlock(wx, wy, wz, out int blockId)
                            && blockId > 0 && blockId < 256 && BlockRegistry.IsOpaque(blockId))
                            id = (byte)blockId;
                        _mirrorVolume[write++] = id;
                        if (id != 0)
                            _mirrorBricks[bz + by + x / MirrorBrickSize] = 1;
                    }
                }
            }

            _gd.UpdateTexture(_mirrorVolumeTexture, _mirrorVolume, 0, 0, 0,
                MirrorVolumeSize, MirrorVolumeSize, MirrorVolumeSize, 0, 0);
            _gd.UpdateTexture(_mirrorBrickTexture!, _mirrorBricks, 0, 0, 0,
                MirrorBrickGrid, MirrorBrickGrid, MirrorBrickGrid, 0, 0);
        }

        private void UpdateMirrorWander()
        {
            long now = _mirrorColorClock.ElapsedTicks;
            float dt = _mirrorWanderTicks < 0
                ? 0f
                : (float)((now - _mirrorWanderTicks) / (double)System.Diagnostics.Stopwatch.Frequency);
            _mirrorWanderTicks = now;
            if (dt > 0.25f) dt = 0.25f;

            _mirrorWanderRetargetIn -= dt;
            if (_mirrorWanderRetargetIn <= 0f || (_mirrorWanderTarget - _mirrorWanderPos).LengthSquared() < 1f)
            {
                _mirrorWanderTarget = RandomMirrorWanderPoint();
                _mirrorWanderRetargetIn = 0.7f + (float)_mirrorWanderRandom.NextDouble() * 1.3f;
            }

            float ease = MathF.Min(1f, dt * 4.5f);
            _mirrorWanderPos += (_mirrorWanderTarget - _mirrorWanderPos) * ease;
        }

        private Vector3 RandomMirrorWanderPoint()
        {
            // Uniform point in a 6-block sphere, so the viewpoint can swing in any direction.
            const float radius = 6f;
            float z = (float)(_mirrorWanderRandom.NextDouble() * 2.0 - 1.0);
            float angle = (float)(_mirrorWanderRandom.NextDouble() * Math.PI * 2.0);
            float r = radius * MathF.Cbrt((float)_mirrorWanderRandom.NextDouble());
            float s = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
            return new Vector3(s * MathF.Cos(angle) * r, z * r, s * MathF.Sin(angle) * r);
        }

        private void UpdateMirrorDataUniforms()
        {
            Array.Clear(_mirrorFaceMatrices);
            _mirrorFaceMatrices[0] = _fogParams[0];
            _mirrorFaceMatrices[1] = _fogParams[1];
            _mirrorFaceMatrices[2] = _fogParams[2];
            _mirrorFaceMatrices[3] = 0.03f;
            _mirrorFaceMatrices[4] = _mirrorVolumeOriginX;
            _mirrorFaceMatrices[5] = _mirrorVolumeOriginY;
            _mirrorFaceMatrices[6] = _mirrorVolumeOriginZ;
            _mirrorFaceMatrices[7] = MirrorVolumeSize;
            _mirrorFaceMatrices[8] = _renderCameraPosition.X;
            _mirrorFaceMatrices[9] = _renderCameraPosition.Y;
            _mirrorFaceMatrices[10] = _renderCameraPosition.Z;
            _mirrorFaceMatrices[11] = 0f;
            _mirrorFaceMatrices[12] = _renderOriginX;
            _mirrorFaceMatrices[13] = _renderOriginY;
            _mirrorFaceMatrices[14] = _renderOriginZ;
            _mirrorFaceMatrices[15] = 0f;
            _mirrorFaceMatrices[16] = _fogParams[4];
            _mirrorFaceMatrices[17] = _fogParams[5];
            // fogRange.z carries the animation clock (seconds) into the shader.
            _mirrorFaceMatrices[18] = (float)_mirrorColorClock.Elapsed.TotalSeconds;
            _mirrorFaceMatrices[19] = 0f;
            _mirrorFaceMatrices[20] = _mirrorWanderPos.X;
            _mirrorFaceMatrices[21] = _mirrorWanderPos.Y;
            _mirrorFaceMatrices[22] = _mirrorWanderPos.Z;
            _mirrorFaceMatrices[23] = 0f;
        }
    }
}
