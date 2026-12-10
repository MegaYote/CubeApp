using System;
using System.Collections.Generic;
using System.Numerics;
using Veldrid;
using Veldrid.SPIRV;

namespace Cubuild.Renderer
{
    public sealed partial class VeldridRenderer
    {
        internal const int FancyMirrorFaceBudget = 3;
        internal enum MirrorReflectionMode { BasicScreenSpace, FancyPlanar }

        // The planar reflection is rendered at half the scene resolution so it stays cheap while
        // still covering the whole screen (one shared render serves every mirror face).
        internal const uint PlanarMirrorMinSize = 64;
        internal const uint PlanarMirrorResolutionDivisor = 2;
        internal const int MirrorSettingsFloatCount = 32;
        internal const int MirrorSettingsMatrixOffset = 16;
        internal const uint MirrorAlphaMode = 3u;
        internal const float MirrorAlphaSentinel = -300f;
        // Real reflective mirrors share mode 3 but decode to -301 (alphaByte 254), so the main
        // pass can skip them (the reflection pass owns those faces) while disco faces (-300)
        // keep their main-pass disco shading. alphaByte is otherwise unused for sentinel faces.
        internal const float RealMirrorAlphaSentinel = -301f;
        internal const uint RealMirrorAlphaByte = 254u;
        internal const uint MirrorCubeFaceSize = 128u;
        internal const uint MirrorCubeCols = 3u;
        internal const uint MirrorCubeRows = 2u;
        // Cube-camera capture directions in atlas tile order (+X,-X,+Y,-Y,+Z,-Z). The up hints
        // must match cubeFaceUv() in the mirror fragment shader exactly.
        private static readonly (Vector3 Forward, Vector3 Up)[] MirrorCubeDirs =
        {
            (new Vector3(1f, 0f, 0f), new Vector3(0f, 1f, 0f)),
            (new Vector3(-1f, 0f, 0f), new Vector3(0f, 1f, 0f)),
            (new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -1f)),
            (new Vector3(0f, -1f, 0f), new Vector3(0f, 0f, 1f)),
            (new Vector3(0f, 0f, 1f), new Vector3(0f, 1f, 0f)),
            (new Vector3(0f, 0f, -1f), new Vector3(0f, 1f, 0f)),
        };
        // MrCrayfish Furniture Mod-style virtual mirror camera: a square render from an eye
        // just behind the pane looking at the player, stretched over the face (their defaults
        // are 64px quality / 80 degree FOV; we render a bit larger and texel-quantize).
        internal static uint MirrorSettingsBufferSizeBytes => (uint)(MirrorSettingsFloatCount * sizeof(float));
        private Texture? _mirrorPlanarColorTexture;
        private Texture? _mirrorPlanarDepthTexture;
        private TextureView? _mirrorPlanarView;
        private Framebuffer? _mirrorPlanarFramebuffer;
        private ResourceSet? _mirrorPlanarSet;
        private ResourceSet? _activeMirrorTextureSet;

        private readonly struct ReflectedCamera
        {
            public Vector3 Position { get; }
            public Vector3 Forward { get; }
            public Vector3 Right { get; }
            public Vector3 Up { get; }
            // Oblique-clipped VP used to RENDER the reflected scene (near plane == mirror face).
            public Matrix4x4 ViewProjection { get; }
            // Clean VP (no oblique near-plane) used to PROJECT surface points when sampling the
            // reflection. It maps to the same screen pixel as ViewProjection (the oblique clip only
            // rewrites clip.z), but keeps mirror-surface points well inside the depth range so the
            // sample is not rejected by the shader's z guard.
            public Matrix4x4 SampleViewProjection { get; }
            public Matrix4x4 SkyViewProjection { get; }

            public ReflectedCamera(Vector3 position, Vector3 forward, Vector3 right, Vector3 up,
                Matrix4x4 viewProjection, Matrix4x4 sampleViewProjection, Matrix4x4 skyViewProjection)
            {
                Position = position;
                Forward = forward;
                Right = right;
                Up = up;
                ViewProjection = viewProjection;
                SampleViewProjection = sampleViewProjection;
                SkyViewProjection = skyViewProjection;
            }
        }

        internal static MirrorReflectionMode GetMirrorReflectionMode(bool fancyReflections) =>
            fancyReflections ? MirrorReflectionMode.FancyPlanar : MirrorReflectionMode.BasicScreenSpace;

        internal static int ClampFancyMirrorFaceCount(int candidateCount) =>
            Math.Clamp(candidateCount, 0, FancyMirrorFaceBudget);

        internal static bool TryProjectMirrorUv(Matrix4x4 viewProjection, Vector3 point, out Vector2 uv)
        {
            var clip = Vector4.Transform(new Vector4(point, 1f), viewProjection);
            if (!float.IsFinite(clip.X) || !float.IsFinite(clip.Y) || !float.IsFinite(clip.Z)
                || !float.IsFinite(clip.W) || clip.W <= 0.0001f
                || clip.X < -clip.W || clip.X > clip.W
                || clip.Y < -clip.W || clip.Y > clip.W
                || clip.Z < 0f || clip.Z > clip.W)
            {
                uv = default;
                return false;
            }

            uv = new Vector2(clip.X / clip.W * 0.5f + 0.5f,
                1f - (clip.Y / clip.W * 0.5f + 0.5f));
            return float.IsFinite(uv.X) && float.IsFinite(uv.Y)
                && uv.X >= 0f && uv.X <= 1f && uv.Y >= 0f && uv.Y <= 1f;
        }

        internal static Vector3 MirrorFaceCell(Vector3 facePoint, uint faceDirection)
        {
            Vector3 normal = faceDirection switch
            {
                1u => Vector3.UnitX,
                2u => -Vector3.UnitX,
                3u => Vector3.UnitY,
                4u => -Vector3.UnitY,
                5u => Vector3.UnitZ,
                _ => -Vector3.UnitZ,
            };
            var cell = facePoint - normal * 0.5001f;
            return new Vector3(MathF.Floor(cell.X), MathF.Floor(cell.Y), MathF.Floor(cell.Z));
        }

        internal static bool MirrorFaceMatches(Vector3 facePoint, uint faceDirection,
            Vector3 selectedCell, uint selectedDirection) =>
            faceDirection == selectedDirection && MirrorFaceCell(facePoint, faceDirection) == selectedCell;

        internal readonly struct MirrorFaceDescriptor
        {
            public Cubuild.Point3D BlockPosition { get; }
            public Cubuild.Point3D Normal { get; }
            public uint FaceDirection { get; }

            public MirrorFaceDescriptor(Cubuild.Point3D blockPosition, Cubuild.Point3D normal)
            {
                BlockPosition = blockPosition;
                Normal = normal;
                FaceDirection = EncodeCloudShadowFaceDirection(normal);
            }
        }

        private readonly Dictionary<Cubuild.ChunkCoordinates, MirrorFaceDescriptor[]> _mirrorFacesByChunk = new();
        private readonly List<(MirrorFaceDescriptor Face, float DistanceSquared)> _mirrorCandidates = new(FancyMirrorFaceBudget);
        private readonly List<DrawEntry> _mirrorDrawCommands = new();
        private uint[] _mirrorCullData = Array.Empty<uint>();
        private readonly System.Diagnostics.Stopwatch _mirrorDebugClock = System.Diagnostics.Stopwatch.StartNew();
        private long _mirrorDebugNextMs;
        private bool _inMirrorScene;
        private bool HasMirrorFaces => _mirrorFacesByChunk.Count != 0;

        internal static MirrorFaceDescriptor[] BuildMirrorFaceDescriptors(
            IReadOnlyList<Cubuild.MeshFace> faces)
        {
            int count = 0;
            for (int i = 0; i < faces.Count; i++)
                if (faces[i].IsMirror) count++;
            if (count == 0) return Array.Empty<MirrorFaceDescriptor>();

            var result = new MirrorFaceDescriptor[count];
            int write = 0;
            for (int i = 0; i < faces.Count; i++)
            {
                var face = faces[i];
                if (face.IsMirror)
                    result[write++] = new MirrorFaceDescriptor(face.BlockPosition, face.Normal);
            }
            return result;
        }

        private void CreateMirrorPipeline(ResourceFactory factory, Shader worldVertexShader,
            VertexLayoutDescription vertexLayout)
        {
            const string fragmentCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=2) in vec4 vColor;
layout(location=3) in vec3 vWorldPos;
layout(location=5) flat in uint vLightPacked;
layout(location=6) flat in uint vFaceDirection;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; ivec4 renderOrigin; };
layout(set=2, binding=0) uniform FogParams {
    vec4 fogColor;
    vec2 fogRange;
    vec2 lightParams;
    vec4 cameraPos;
    vec4 hiddenCell;
    vec4 cloudShadowSun;
    vec4 cloudShadowScrollU;
    vec4 cloudShadowScrollV;
    vec4 cloudShadowAltitudes;
    uvec4 cloudShadowRows[24];
    vec4 worldOrigin;
};
layout(set=3, binding=0) uniform texture2D uMirrorScene;
layout(set=3, binding=1) uniform sampler uMirrorSampler;
layout(set=3, binding=2) uniform MirrorSettings {
    vec4 mirrorOptions; // x = planar reflection available, y = debug visualization
    vec4 fancyFaces[3]; // unused (kept for the std140 matrix offset)
    mat4 reflectedProjView;
};
layout(set=3, binding=3) uniform texture2D uMirrorFallbackScene;
layout(set=3, binding=4) uniform sampler uMirrorFallbackSampler;
layout(location=0) out vec4 outColor;
vec3 normalForFace(uint direction) {
    if (direction == 1u) return vec3(1.0, 0.0, 0.0);
    if (direction == 2u) return vec3(-1.0, 0.0, 0.0);
    if (direction == 3u) return vec3(0.0, 1.0, 0.0);
    if (direction == 4u) return vec3(0.0, -1.0, 0.0);
    if (direction == 5u) return vec3(1.0, 0.0, 0.0);
    return vec3(0.0, 0.0, -1.0);
}
vec3 faceUForDirection(uint direction) {
    if (direction == 1u) return vec3(0.0, 0.0, -1.0);
    if (direction == 2u) return vec3(0.0, 0.0, 1.0);
    if (direction == 5u) return vec3(1.0, 0.0, 0.0);
    if (direction == 6u) return vec3(-1.0, 0.0, 0.0);
    return vec3(1.0, 0.0, 0.0);
}
vec3 faceVForDirection(uint direction) {
    if (direction == 3u) return vec3(0.0, 0.0, -1.0);
    if (direction == 4u) return vec3(0.0, 0.0, 1.0);
    return vec3(0.0, -1.0, 0.0);
}
vec2 cubeFaceUv(vec3 d, vec3 fwd, vec3 upHint) {
    vec3 zaxis = -fwd;
    vec3 xaxis = normalize(cross(upHint, zaxis));
    vec3 yaxis = cross(zaxis, xaxis);
    float denom = max(dot(d, fwd), 1e-5);
    vec2 ndc = vec2(dot(d, xaxis) / denom, dot(d, yaxis) / denom);
    return vec2(ndc.x * 0.5 + 0.5, 1.0 - (ndc.y * 0.5 + 0.5));
}
void main() {
    // Only real mirror faces reach here: disco faces (-300) are shaded by the main pass and
    // everything else is ordinary geometry drawn by the scene passes.
    // TEMP DEBUG (env CUBUILD_MIRROR_ALPHA=1): encode vColor.a bands for every fragment.
    if (mirrorOptions.z > 0.5) {
        vec3 dbgBand = vColor.a < -300.5 ? vec3(1.0, 0.0, 1.0)
            : (vColor.a < -250.0 ? vec3(0.0, 1.0, 0.0)
            : (vColor.a < -150.0 ? vec3(0.0, 0.0, 1.0)
            : (vColor.a < -50.0 ? vec3(0.0, 1.0, 1.0) : vec3(1.0, 0.0, 0.0))));
        outColor = vec4(dbgBand, 1.0); return;
    }
    if (vColor.a > -300.5) discard;
    vec3 normal = normalForFace(vFaceDirection);

    vec2 uv = fract(vLocalUV);
    bool cubeHit = false;
    vec3 reflectedColor = vec3(0.0);
    if (mirrorOptions.x > 0.5) {
        // Cube-camera atlas captured at the nearest mirror block centre: select the tile by
        // dominant axis of the reflected ray and map the direction to face-local UVs.
        vec3 refl = reflect(normalize(vWorldPos - cameraPos.xyz), normal);
        vec2 faceUv;
        int tile;
        if (refl.x >= abs(refl.y) && refl.x >= abs(refl.z)) { faceUv = cubeFaceUv(refl, vec3(1.0, 0.0, 0.0), vec3(0.0, 1.0, 0.0)); tile = 0; }
        else if (-refl.x >= abs(refl.y) && -refl.x >= abs(refl.z)) { faceUv = cubeFaceUv(refl, vec3(-1.0, 0.0, 0.0), vec3(0.0, 1.0, 0.0)); tile = 1; }
        else if (refl.y >= abs(refl.z)) { faceUv = cubeFaceUv(refl, vec3(0.0, 1.0, 0.0), vec3(0.0, 0.0, -1.0)); tile = 2; }
        else if (-refl.y >= abs(refl.z)) { faceUv = cubeFaceUv(refl, vec3(0.0, -1.0, 0.0), vec3(0.0, 0.0, 1.0)); tile = 3; }
        else if (refl.z >= abs(refl.x)) { faceUv = cubeFaceUv(refl, vec3(0.0, 0.0, 1.0), vec3(0.0, 1.0, 0.0)); tile = 4; }
        else { faceUv = cubeFaceUv(refl, vec3(0.0, 0.0, -1.0), vec3(0.0, 1.0, 0.0)); tile = 5; }
        vec2 atlasUv = (vec2(float(tile % 3), float(tile / 3)) + faceUv) / vec2(3.0, 2.0);
        reflectedColor = texture(sampler2D(uMirrorScene, uMirrorSampler), atlasUv).rgb;
        cubeHit = true;
    }
    if (!cubeHit) {
        // Basic mode (Fancy Reflections off) or the sample fell outside the reflected camera:
        // fall back to a polished steel surface so a mirror always reads as a solid block.
        reflectedColor = vec3(0.32, 0.36, 0.42);
    }
    // Panel frame: darken the outer texel ring so the face reads as a solid panel even when
    // the reflection happens to match the background behind the block.
    vec2 edgeDist = min(uv, 1.0 - uv);
    float frame = smoothstep(0.0, 0.09, min(edgeDist.x, edgeDist.y));
    reflectedColor *= mix(0.45, 1.0, frame);
    // Debug visualization (mirrorOptions.y, CUBUILD_MIRROR_DEBUG=1): magenta = no cube sample.
    if (mirrorOptions.y > 0.5) {
        outColor = cubeHit ? vec4(reflectedColor, 1.0) : vec4(1.0, 0.0, 1.0, 1.0);
        return;
    }
    outColor = vec4(reflectedColor * max(vColor.rgb, vec3(0.28)), 1.0);
}";

            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fragmentCode, "main", ShaderStages.Fragment,
                GlslCompileOptions.Default);
            var fragmentShader = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            _mirrorSceneLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("uMirrorScene", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uMirrorSampler", ResourceKind.Sampler, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("MirrorSettings", ResourceKind.UniformBuffer, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uMirrorFallbackScene", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uMirrorFallbackSampler", ResourceKind.Sampler, ShaderStages.Fragment)));
            _mirrorSceneSampler = factory.CreateSampler(SamplerDescription.Point);
            _mirrorSettingsBuffer = factory.CreateBuffer(new BufferDescription(
                MirrorSettingsBufferSizeBytes, BufferUsage.UniformBuffer | BufferUsage.Dynamic));

            var shaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { worldVertexShader, fragmentShader });
            _mirrorPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid,
                    FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout, _mirrorSceneLayout },
                ShaderSet = shaderSet,
                Outputs = _sc.Framebuffer.OutputDescription,
            });
            DiscoLog("mirror pipeline created ok");
        }

        private void EnsureMirrorTargets(uint width, uint height, PixelFormat colorFormat,
            PixelFormat depthFormat, bool scaled)
        {
            uint planarWidth = MirrorCubeFaceSize * MirrorCubeCols;
            uint planarHeight = MirrorCubeFaceSize * MirrorCubeRows;
            if (_mirrorTargetWidth == width && _mirrorTargetHeight == height
                && _mirrorPlanarWidth == planarWidth && _mirrorPlanarHeight == planarHeight
                && _mirrorTargetFormat == colorFormat && _mirrorSceneTexture != null
                && (scaled || _mirrorWorldFramebuffer != null)
                && _mirrorPlanarFramebuffer != null && _mirrorPlanarSet != null) return;

            DisposeMirrorTargets();
            var factory = _gd.ResourceFactory;
            _mirrorSceneTexture = factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1,
                colorFormat, TextureUsage.Sampled));
            _mirrorSceneView = factory.CreateTextureView(_mirrorSceneTexture);
            _mirrorPlanarColorTexture = factory.CreateTexture(TextureDescription.Texture2D(
                planarWidth, planarHeight, 1, 1, colorFormat,
                TextureUsage.RenderTarget | TextureUsage.Sampled));
            _mirrorPlanarDepthTexture = factory.CreateTexture(TextureDescription.Texture2D(
                planarWidth, planarHeight, 1, 1, depthFormat, TextureUsage.DepthStencil));
            _mirrorPlanarView = factory.CreateTextureView(_mirrorPlanarColorTexture);
            _mirrorPlanarFramebuffer = factory.CreateFramebuffer(new FramebufferDescription(
                _mirrorPlanarDepthTexture, _mirrorPlanarColorTexture));
            if (!scaled)
            {
                _mirrorWorldColorTexture = factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1,
                    colorFormat, TextureUsage.RenderTarget | TextureUsage.Sampled));
                _mirrorWorldDepthTexture = factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1,
                    depthFormat, TextureUsage.DepthStencil));
                _mirrorWorldFramebuffer = factory.CreateFramebuffer(new FramebufferDescription(
                    _mirrorWorldDepthTexture, _mirrorWorldColorTexture));
            }
            _mirrorTargetWidth = width;
            _mirrorTargetHeight = height;
            _mirrorPlanarWidth = planarWidth;
            _mirrorPlanarHeight = planarHeight;
            _mirrorTargetFormat = colorFormat;
            if (_mirrorSceneLayout != null && _mirrorSceneSampler != null && _mirrorSettingsBuffer != null)
            {
                CreateMirrorResourceSets(factory);
            }
            if (_blitLayout != null)
            {
                var blitSampler = _pixelatedUpscale ? _blitSamplerNearest : _blitSamplerLinear;
                _mirrorBlitResourceSet = factory.CreateResourceSet(new ResourceSetDescription(
                    _blitLayout, _mirrorSceneView, blitSampler));
            }
        }

        // (Re)creates the two mirror sampler sets. Runs whenever the mirror targets are rebuilt.
        private void CreateMirrorResourceSets(ResourceFactory factory)
        {
            _mirrorSceneSet?.Dispose();
            _mirrorSceneSet = null;
            _mirrorPlanarSet?.Dispose();
            _mirrorPlanarSet = null;
            if (_mirrorSceneLayout == null || _mirrorSceneSampler == null || _mirrorSettingsBuffer == null
                || _mirrorSceneView == null || _mirrorPlanarView == null) return;
            _mirrorSceneSet = factory.CreateResourceSet(new ResourceSetDescription(
                _mirrorSceneLayout, _mirrorSceneView, _mirrorSceneSampler, _mirrorSettingsBuffer,
                _mirrorSceneView, _mirrorSceneSampler));
            _mirrorPlanarSet = factory.CreateResourceSet(new ResourceSetDescription(
                _mirrorSceneLayout, _mirrorPlanarView, _mirrorSceneSampler, _mirrorSettingsBuffer,
                _mirrorSceneView, _mirrorSceneSampler));
        }

        private void DisposeMirrorTargets()
        {
            _mirrorSceneSet?.Dispose();
            _mirrorSceneSet = null;
            _mirrorPlanarSet?.Dispose();
            _mirrorPlanarSet = null;
            _mirrorPlanarFramebuffer?.Dispose();
            _mirrorPlanarFramebuffer = null;
            _mirrorPlanarView?.Dispose();
            _mirrorPlanarView = null;
            _mirrorPlanarDepthTexture?.Dispose();
            _mirrorPlanarDepthTexture = null;
            _mirrorPlanarColorTexture?.Dispose();
            _mirrorPlanarColorTexture = null;
            _mirrorBlitResourceSet?.Dispose();
            _mirrorBlitResourceSet = null;
            _mirrorSceneView?.Dispose();
            _mirrorSceneView = null;
            _mirrorSceneTexture?.Dispose();
            _mirrorSceneTexture = null;
            _mirrorWorldFramebuffer?.Dispose();
            _mirrorWorldFramebuffer = null;
            _mirrorWorldDepthTexture?.Dispose();
            _mirrorWorldDepthTexture = null;
            _mirrorWorldColorTexture?.Dispose();
            _mirrorWorldColorTexture = null;
            _mirrorTargetWidth = 0;
            _mirrorTargetHeight = 0;
            _mirrorPlanarWidth = 0;
            _mirrorPlanarHeight = 0;
            _activeMirrorTextureSet = null;
        }

        private static readonly bool DiscoDebug = Environment.GetEnvironmentVariable("CUBUILD_DISCO_DEBUG") == "1";
        private static long _discoDebugNextMs;

        private static void DiscoLog(string message)
        {
            if (!DiscoDebug) return;
            long now = Environment.TickCount64;
            if (now < _discoDebugNextMs) return;
            _discoDebugNextMs = now + 2000;
            try
            {
                File.AppendAllText(UserDataPaths.GetLogFilePath("disco-debug.log"),
                    DateTime.Now.ToString("HH:mm:ss") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        private void DrawMirrorReflections(CommandList commandList, bool scaled)
        {
            if (!HasMirrorFaces || _mirrorPipeline == null || _mirrorSceneSet == null
                || _mirrorSceneTexture == null || _drawCommands.Count == 0) return;

            _mirrorDrawCommands.Clear();
            foreach (var draw in _drawCommands)
                if (_mirrorFacesByChunk.ContainsKey(draw.Coord)) _mirrorDrawCommands.Add(draw);
            if (_mirrorDrawCommands.Count == 0) return;

            UpdateMirrorCandidates();

            // Basic composite first (settings cleared: dark polished fallback), then the planar
            // composite overwrites it when a reflected-camera render is available.
            Array.Clear(_mirrorSettings);
            _mirrorSettings[2] = MirrorAlphaDebug ? 1f : 0f;
            commandList.UpdateBuffer(_mirrorSettingsBuffer!, 0, _mirrorSettings);
            _activeMirrorTextureSet = _mirrorSceneSet;
            commandList.SetFramebuffer(scaled ? _scaleFramebuffer! : _mirrorWorldFramebuffer!);
            commandList.SetFullViewport(0);
                        // Direct draws for the mirror slice: bypassing the indirect/cull machinery matters
            // here because the shared indirect scratch/args are rebuilt by every other pass and
            // the mirror subset goes missing through it (verified: direct draws rasterize,
            // indirect mirror draws produced no fragments). Mirror chunks are few, so the
            // per-chunk DrawIndexed cost is negligible. The fragment shader discards everything
            // except real mirror faces, exactly as the indirect path relied on.
            commandList.SetPipeline(_mirrorPipeline);
            commandList.SetGraphicsResourceSet(0, _projViewSet);
            if (_textureSet != null) commandList.SetGraphicsResourceSet(1, _textureSet);
            commandList.SetGraphicsResourceSet(2, _fogSet);
            commandList.SetGraphicsResourceSet(3, _activeMirrorTextureSet ?? _mirrorSceneSet);
            commandList.SetVertexBuffer(0, _megaVertexBuffer);
            commandList.SetIndexBuffer(_megaIndexBuffer, IndexFormat.UInt16);
            foreach (var draw in _mirrorDrawCommands)
            {
                var cmd = draw.Cmd;
                commandList.DrawIndexed(cmd.IndexCount, cmd.InstanceCount, cmd.FirstIndex, (int)cmd.VertexOffset, cmd.FirstInstance);
            }

            int selectedFaceCount = ClampFancyMirrorFaceCount(_mirrorCandidates.Count);
            WriteMirrorDiagnostics(scaled, selectedFaceCount);
            if (GetMirrorReflectionMode(_hud.FancyReflections) != MirrorReflectionMode.FancyPlanar
                || selectedFaceCount == 0 || _mirrorPlanarFramebuffer == null || _mirrorPlanarSet == null
                || !_viewProjection.HasValue)
                return;

            var originalViewProjection = _viewProjection.Value;
            var originalRenderCameraPosition = _renderCameraPosition;
            var originalSkyForward = _skyCameraForward;
            var originalSkyRight = _skyCameraRight;
            var originalSkyUp = _skyCameraUp;
            var originalFog = (float[])_fogParams.Clone();
            var originalSkyMatrix = BuildSkyViewProjection(originalViewProjection);

            // Cube-camera capture: render the scene six ways (90 degree FOV, square tiles)
            // from the nearest mirror block centre into one 3x2 atlas. The mirror shader
            // samples by reflection direction, so every face orientation reflects correctly
            // with no plane math. DrawMirrorCameraScene includes the local player (forced
            // in via _inMirrorScene), so you see yourself in the mirror like the mod.
            var centreFace = _mirrorCandidates[0].Face;
            var centre = new Vector3(
                (float)(centreFace.BlockPosition.X - _renderOriginX) + 0.5f,
                (float)(centreFace.BlockPosition.Y - _renderOriginY) + 0.5f,
                (float)(centreFace.BlockPosition.Z - _renderOriginZ) + 0.5f);
            var cubeProjection = Matrix4x4.CreatePerspectiveFieldOfView(
                MathF.PI / 2f, 1f, _nearPlane, _farPlane);

            commandList.SetFramebuffer(_mirrorPlanarFramebuffer!);
            commandList.SetFullViewport(0);
            commandList.ClearColorTarget(0, new RgbaFloat(_fogParams[0], _fogParams[1], _fogParams[2], 1f));
            commandList.ClearDepthStencil(1f);

            for (int tile = 0; tile < 6; tile++)
            {
                var (fwd, upHint) = MirrorCubeDirs[tile];
                var view = Matrix4x4.CreateLookAt(centre, centre + fwd, upHint);
                if (!Matrix4x4.Invert(view, out var inverseView)) continue;
                var skyView = view;
                skyView.M41 = 0f;
                skyView.M42 = 0f;
                skyView.M43 = 0f;
                var right = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, inverseView));
                var up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, inverseView));
                int tileX = (int)(tile % 3) * (int)MirrorCubeFaceSize;
                int tileY = (int)(tile / 3) * (int)MirrorCubeFaceSize;
                commandList.SetViewport(0, new Viewport(tileX, tileY,
                    MirrorCubeFaceSize, MirrorCubeFaceSize, 0f, 1f));
                SetMirrorCameraUniforms(commandList, view * cubeProjection, centre, fwd, right, up,
                    skyView * cubeProjection);
                _inMirrorScene = true;
                try { DrawMirrorCameraScene(commandList); }
                finally { _inMirrorScene = false; }
            }

            Array.Copy(originalFog, _fogParams, _fogParams.Length);
            SetMirrorCameraUniforms(commandList, originalViewProjection, originalRenderCameraPosition,
                originalSkyForward, originalSkyRight, originalSkyUp, originalSkyMatrix);
            commandList.SetFramebuffer(scaled ? _scaleFramebuffer! : _mirrorWorldFramebuffer!);
            commandList.SetFullViewport(0);
            WriteMirrorSettings(commandList, Matrix4x4.Identity);
            _activeMirrorTextureSet = _mirrorPlanarSet;
            // Direct draws for the mirror slice: bypassing the indirect/cull machinery matters
            // here because the shared indirect scratch/args are rebuilt by every other pass and
            // the mirror subset goes missing through it (verified: direct draws rasterize,
            // indirect mirror draws produced no fragments). Mirror chunks are few, so the
            // per-chunk DrawIndexed cost is negligible. The fragment shader discards everything
            // except real mirror faces, exactly as the indirect path relied on.
            commandList.SetPipeline(_mirrorPipeline);
            commandList.SetGraphicsResourceSet(0, _projViewSet);
            if (_textureSet != null) commandList.SetGraphicsResourceSet(1, _textureSet);
            commandList.SetGraphicsResourceSet(2, _fogSet);
            commandList.SetGraphicsResourceSet(3, _activeMirrorTextureSet ?? _mirrorSceneSet);
            commandList.SetVertexBuffer(0, _megaVertexBuffer);
            commandList.SetIndexBuffer(_megaIndexBuffer, IndexFormat.UInt16);
            foreach (var draw in _mirrorDrawCommands)
            {
                var cmd = draw.Cmd;
                commandList.DrawIndexed(cmd.IndexCount, cmd.InstanceCount, cmd.FirstIndex, (int)cmd.VertexOffset, cmd.FirstInstance);
            }

            // Camera uniforms and culling state are restored before the screen-space composite.
            _activeMirrorTextureSet = _mirrorSceneSet;
        }

        private void DrawMirrorCameraScene(CommandList commandList)
        {
            // Deliberately render only the scene passes here. This method never calls the mirror
            // compositor, so mirror surfaces in the reflected view stay ordinary base material.
            RecordMirrorSky(commandList, 1f);
            DrawWorldPass(commandList, _drawCommands, _indirectScratch, _pipeline, ref _opaqueCullData);
            if (_cutoutDrawCommands.Count > 0)
                DrawWorldPass(commandList, _cutoutDrawCommands, _cutoutIndirectScratch, _cutoutPipeline, ref _cutoutCullData);
            if (_glassDrawCommands.Count > 0)
                DrawWorldPass(commandList, _glassDrawCommands, _glassIndirectScratch, _glassPipeline, ref _glassCullData);

            // These are world-space scene geometry and use the same reflected projection uniform.
            DrawFallingBlocks(commandList);
            DrawItemDrops(commandList);
            DrawDucks(commandList);
            DrawPlayers(commandList);
            DrawModelMobs(commandList);

            if (_transparentNonTopDrawCommands.Count > 0)
                DrawWorldPass(commandList, _transparentNonTopDrawCommands, _transparentNonTopIndirectScratch,
                    _transparentPipeline, ref _transparentNonTopCullData);
            if (_transparentTopDrawCommands.Count > 0)
                DrawWorldPass(commandList, _transparentTopDrawCommands, _transparentTopIndirectScratch,
                    _transparentPipeline, ref _transparentTopCullData);
            if (_glassDrawCommands.Count > 0)
                DrawWorldPass(commandList, _glassDrawCommands, _glassIndirectScratch,
                    _translucentPipeline, ref _glassCullData);
        }

        private void RecordMirrorSky(CommandList commandList, float aspect)
        {
            if (_skyPipeline == null || _skyFogSet == null) return;
            var v = _skyVertexScratch;
            SetSkyVertex(v, 0, -1f, -1f, BuildSkyRay(-1f, -1f, aspect));
            SetSkyVertex(v, 1, 1f, -1f, BuildSkyRay(1f, -1f, aspect));
            SetSkyVertex(v, 2, 1f, 1f, BuildSkyRay(1f, 1f, aspect));
            SetSkyVertex(v, 3, -1f, 1f, BuildSkyRay(-1f, 1f, aspect));
            commandList.UpdateBuffer(_skyVertexBuffer, 0, v);
            commandList.SetPipeline(_skyPipeline);
            commandList.SetGraphicsResourceSet(0, _skyFogSet);
            commandList.SetVertexBuffer(0, _skyVertexBuffer);
            commandList.SetIndexBuffer(_skyIndexBuffer, IndexFormat.UInt16);
            commandList.DrawIndexed(6, 1, 0, 0, 0);
            DrawStars(commandList);
            DrawGalaxies(commandList);
            DrawCelestialBodies(commandList);
        }

        private void SetMirrorCameraUniforms(CommandList commandList, Matrix4x4 viewProjection,
            Vector3 position, Vector3 forward, Vector3 right, Vector3 up, Matrix4x4 skyViewProjection)
        {
            _viewProjection = viewProjection;
            _renderCameraPosition = position;
            _skyCameraForward = forward;
            _skyCameraRight = right;
            _skyCameraUp = up;
            _fogParams[8] = position.X;
            _fogParams[9] = position.Y;
            _fogParams[10] = position.Z;
            commandList.UpdateBuffer(_fogBuffer, 0, _fogParams);
            WriteProjectionView(commandList, viewProjection);
            if (_skyMatrixBuffer != null)
                commandList.UpdateBuffer(_skyMatrixBuffer, 0, ref skyViewProjection);
            ExtractFrustumPlanes(viewProjection);
        }

        private void WriteProjectionView(CommandList commandList, Matrix4x4 viewProjection)
        {
            var projectionView = new ProjectionViewUniform
            {
                ProjectionView = viewProjection,
                OriginX = _renderOriginX,
                OriginY = _renderOriginY,
                OriginZ = _renderOriginZ,
                Padding = 0,
                // Keep the disco clock/wander alive: this write happens mid-frame for the mirror
                // pass and would otherwise stomp the values uploaded by UpdateCamera with zeros.
                MirrorAnim = new Vector4((float)_mirrorColorClock.Elapsed.TotalSeconds, 0f, 0f, 0f),
                MirrorWander = new Vector4(_mirrorWanderPos, 0f),
            };
            commandList.UpdateBuffer(_projViewBuffer, 0, ref projectionView);
        }

        private void WriteMirrorSettings(CommandList commandList, Matrix4x4 reflectedViewProjection)
        {
            Array.Clear(_mirrorSettings);
            _mirrorSettings[0] = 1f;
            _mirrorSettings[1] = MirrorDebugVisualization ? 1f : 0f;
            _mirrorSettings[2] = MirrorAlphaDebug ? 1f : 0f;
            CopyMatrixToSettings(reflectedViewProjection, _mirrorSettings, MirrorSettingsMatrixOffset);
            commandList.UpdateBuffer(_mirrorSettingsBuffer!, 0, _mirrorSettings);
        }

        private static void CopyMatrixToSettings(Matrix4x4 matrix, float[] destination, int offset)
        {
            destination[offset] = matrix.M11; destination[offset + 1] = matrix.M12;
            destination[offset + 2] = matrix.M13; destination[offset + 3] = matrix.M14;
            destination[offset + 4] = matrix.M21; destination[offset + 5] = matrix.M22;
            destination[offset + 6] = matrix.M23; destination[offset + 7] = matrix.M24;
            destination[offset + 8] = matrix.M31; destination[offset + 9] = matrix.M32;
            destination[offset + 10] = matrix.M33; destination[offset + 11] = matrix.M34;
            destination[offset + 12] = matrix.M41; destination[offset + 13] = matrix.M42;
            destination[offset + 14] = matrix.M43; destination[offset + 15] = matrix.M44;
        }

        private Matrix4x4 BuildProjection()
        {
            return Matrix4x4.CreatePerspectiveFieldOfView((float)(Math.PI / 2.0),
                (float)_sc.Framebuffer.Width / _sc.Framebuffer.Height, _nearPlane, _farPlane);
        }

        private ReflectedCamera? BuildReflectedCamera(MirrorFaceDescriptor face, Matrix4x4 mainViewProjection)
        {
            var projection = BuildProjection();
            if (!Matrix4x4.Invert(projection, out var inverseProjection)) return null;
            var mainView = mainViewProjection * inverseProjection;
            if (!Matrix4x4.Invert(mainView, out var inverseView)) return null;

            var normal = new Vector3((float)face.Normal.X, (float)face.Normal.Y, (float)face.Normal.Z);
            var planePoint = new Vector3(
                (float)(face.BlockPosition.X - _renderOriginX) + 0.5f + normal.X * 0.501f,
                (float)(face.BlockPosition.Y - _renderOriginY) + 0.5f + normal.Y * 0.501f,
                (float)(face.BlockPosition.Z - _renderOriginZ) + 0.5f + normal.Z * 0.501f);
            var cameraPosition = ReflectPoint(_renderCameraPosition, planePoint, normal);
            var forward = Vector3.Normalize(ReflectVector(Vector3.TransformNormal(-Vector3.UnitZ, inverseView), normal));
            var up = Vector3.Normalize(ReflectVector(Vector3.TransformNormal(Vector3.UnitY, inverseView), normal));
            var view = Matrix4x4.CreateLookAt(cameraPosition, cameraPosition + forward, up);
            if (!Matrix4x4.Invert(view, out var reflectedInverseView)) return null;

            // Oblique near-plane clipping keeps only geometry on the viewer's side of the mirror,
            // for terrain and every existing entity shader without backend-specific clip-distance state.
            var clipPoint = planePoint + normal * 0.001f;
            var planeWorld = new Vector4(normal, -Vector3.Dot(normal, clipPoint));
            var planeView = Vector4.Transform(planeWorld, Matrix4x4.Transpose(reflectedInverseView));
            var projectionColumn = Matrix4x4.Transpose(projection);
            if (!Matrix4x4.Invert(projectionColumn, out var inverseProjectionColumn)) return null;
            var clipCorner = new Vector4(SignNotZero(planeView.X), SignNotZero(planeView.Y), 1f, 1f);
            var q = Vector4.Transform(clipCorner, Matrix4x4.Transpose(inverseProjectionColumn));
            float denominator = Vector4.Dot(planeView, q);
            if (Math.Abs(denominator) < 1e-5f) return null;
            var scaledPlane = planeView / denominator;
            projectionColumn.M31 = scaledPlane.X;
            projectionColumn.M32 = scaledPlane.Y;
            projectionColumn.M33 = scaledPlane.Z;
            projectionColumn.M34 = scaledPlane.W;
            var obliqueProjection = Matrix4x4.Transpose(projectionColumn);
            var viewProjection = view * obliqueProjection;
            // Sampling matrix: same view, plain projection. The oblique clip above only rewrites
            // clip.z, so x/y/w (and therefore the sampled pixel) are identical - but on-plane
            // surface points keep a normal depth instead of sitting on the near plane.
            var sampleViewProjection = view * projection;
            var skyView = view;
            skyView.M41 = 0f;
            skyView.M42 = 0f;
            skyView.M43 = 0f;
            var skyViewProjection = skyView * projection;

            var reflectedForward = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, reflectedInverseView));
            var reflectedRight = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, reflectedInverseView));
            var reflectedUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, reflectedInverseView));
            return new ReflectedCamera(cameraPosition, reflectedForward, reflectedRight, reflectedUp,
                viewProjection, sampleViewProjection, skyViewProjection);
        }

        private Matrix4x4 BuildSkyViewProjection(Matrix4x4 viewProjection)
        {
            var projection = BuildProjection();
            if (!Matrix4x4.Invert(projection, out var inverseProjection)) return viewProjection;
            var view = viewProjection * inverseProjection;
            view.M41 = 0f;
            view.M42 = 0f;
            view.M43 = 0f;
            return view * projection;
        }

        private static float SignNotZero(float value) => value < 0f ? -1f : 1f;

        private static Vector3 ReflectVector(Vector3 vector, Vector3 normal) =>
            vector - 2f * Vector3.Dot(vector, normal) * normal;

        private static Vector3 ReflectPoint(Vector3 point, Vector3 planePoint, Vector3 normal) =>
            point - 2f * Vector3.Dot(point - planePoint, normal) * normal;

        // In-plane axes for a face, matching the mesher's tile orientation.
        private static void GetFaceAxes(uint direction, out Vector3 uAxis, out Vector3 vAxis)
        {
            uAxis = direction switch
            {
                1u => new Vector3(0f, 0f, -1f),
                2u => new Vector3(0f, 0f, 1f),
                5u => new Vector3(1f, 0f, 0f),
                6u => new Vector3(-1f, 0f, 0f),
                _ => new Vector3(1f, 0f, 0f),
            };
            vAxis = direction switch
            {
                3u => new Vector3(0f, 0f, -1f),
                4u => new Vector3(0f, 0f, 1f),
                _ => new Vector3(0f, -1f, 0f),
            };
        }

        private void BlitMirrorWorld(CommandList commandList)
        {
            if (_mirrorWorldColorTexture == null || _mirrorSceneTexture == null
                || _mirrorBlitResourceSet == null || _blitPipeline == null) return;
            // Mirrors render to an offscreen target even at native resolution. Copy the completed
            // world back to the swapchain before native-resolution overlays are drawn.
            commandList.CopyTexture(_mirrorWorldColorTexture, _mirrorSceneTexture);
            commandList.SetFramebuffer(_sc.Framebuffer);
            commandList.SetFullViewport(0);
            commandList.SetPipeline(_blitPipeline);
            commandList.SetGraphicsResourceSet(0, _mirrorBlitResourceSet);
            commandList.Draw(3);
        }

        private Texture? _mirrorDumpPlanarStaging;
        private Texture? _mirrorDumpWorldStaging;
        private CommandList? _mirrorDumpCommands;
        private long _mirrorDumpNextMs;
        private static bool MirrorDumpEnabled =>
            Environment.GetEnvironmentVariable("CUBUILD_MIRROR_DUMP") != "0";
        private static bool MirrorDebugVisualization =>
            Environment.GetEnvironmentVariable("CUBUILD_MIRROR_DEBUG") == "1";
        private static bool MirrorAlphaDebug =>
            Environment.GetEnvironmentVariable("CUBUILD_MIRROR_ALPHA") == "1";

        // Reads the planar reflection target and the composited world back to disk (BMP) so the
        // reflection pass can be inspected even when the on-screen result looks wrong. Throttled
        // and only active while mirror faces exist.
        private void TryDumpMirrorTargets()
        {
            if (!MirrorDumpEnabled || !HasMirrorFaces || _mirrorPlanarColorTexture == null) return;
            long now = _mirrorDebugClock.ElapsedMilliseconds;
            if (now < _mirrorDumpNextMs) return;
            _mirrorDumpNextMs = now + 4000;
            try
            {
                var factory = _gd.ResourceFactory;
                _mirrorDumpCommands ??= factory.CreateCommandList();
                DumpTexture(ref _mirrorDumpPlanarStaging, _mirrorPlanarColorTexture, "mirror-planar.bmp");
                if (_mirrorWorldColorTexture != null)
                    DumpTexture(ref _mirrorDumpWorldStaging, _mirrorWorldColorTexture, "mirror-world.bmp");
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(UserDataPaths.GetLogFilePath("mirror-debug.txt"),
                        "dump failed: " + ex.GetType().Name + ": " + ex.Message + Environment.NewLine);
                }
                catch { }
            }
        }

        private void DumpTexture(ref Texture? staging, Texture source, string fileName)
        {
            var factory = _gd.ResourceFactory;
            if (staging == null || staging.Width != source.Width || staging.Height != source.Height
                || staging.Format != source.Format)
            {
                staging?.Dispose();
                staging = factory.CreateTexture(TextureDescription.Texture2D(
                    source.Width, source.Height, 1, 1, source.Format, TextureUsage.Staging));
            }

            var dump = _mirrorDumpCommands!;
            dump.Begin();
            dump.CopyTexture(source, staging);
            dump.End();
            _gd.SubmitCommands(dump);
            _gd.WaitForIdle();

            var mapped = _gd.Map(staging, MapMode.Read);
            try
            {
                WriteBmp(UserDataPaths.GetLogFilePath(fileName), mapped, staging,
                    (int)source.Width, (int)source.Height);
            }
            finally
            {
                _gd.Unmap(staging);
            }
        }

        // Minimal 24-bit bottom-up BMP writer (BGR rows padded to 4 bytes).
        private static unsafe void WriteBmp(string path, MappedResource mapped, Texture staging,
            int width, int height)
        {
            bool sourceIsBgra = staging.Format.ToString().Contains("B8G8R8A8", StringComparison.Ordinal);
            int stride = width * 3;
            int padding = (4 - stride % 4) % 4;
            int rowBytes = stride + padding;
            int imageBytes = rowBytes * height;
            using var stream = File.Create(path);
            using var writer = new System.IO.BinaryWriter(stream);
            writer.Write((byte)'B');
            writer.Write((byte)'M');
            writer.Write(14 + 40 + imageBytes);
            writer.Write(0);
            writer.Write(14 + 40);
            writer.Write(40);
            writer.Write(width);
            writer.Write(height);
            writer.Write((short)1);
            writer.Write((short)24);
            writer.Write(0);
            writer.Write(imageBytes);
            writer.Write(2835);
            writer.Write(2835);
            writer.Write(0);
            writer.Write(0);
            var row = new byte[rowBytes];
            byte* src = (byte*)mapped.Data;
            for (int y = height - 1; y >= 0; y--)
            {
                byte* line = src + (long)y * mapped.RowPitch;
                for (int x = 0; x < width; x++)
                {
                    byte* px = line + x * 4;
                    row[x * 3 + 0] = sourceIsBgra ? px[0] : px[2];
                    row[x * 3 + 1] = px[1];
                    row[x * 3 + 2] = sourceIsBgra ? px[2] : px[0];
                }
                for (int i = 0; i < padding; i++) row[stride + i] = 0;
                writer.Write(row, 0, rowBytes);
            }
        }

        // Throttled diagnostic snapshot of the mirror pipeline, written next to the crash log.        // It answers the questions that are invisible in game: is the planar path selected, does
        // the reflected camera exist, and does its cropped frustum contain any world geometry.
        private void WriteMirrorDiagnostics(bool scaled, int selectedFaceCount)
        {
            if (_mirrorDebugClock.ElapsedMilliseconds < _mirrorDebugNextMs) return;
            _mirrorDebugNextMs = _mirrorDebugClock.ElapsedMilliseconds + 2000;
            try
            {
                int faceTotal = 0;
                foreach (var list in _mirrorFacesByChunk.Values) faceTotal += list.Length;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"chunks={_mirrorFacesByChunk.Count} faces={faceTotal} drawCmds={_mirrorDrawCommands.Count} " +
                    $"candidates={_mirrorCandidates.Count} fancy={_hud.FancyReflections} planarSet={_mirrorPlanarSet != null} " +
                    $"scaled={scaled} hasViewProjection={_viewProjection.HasValue} " +
                    $"planarTarget={_mirrorPlanarWidth}x{_mirrorPlanarHeight} camera=" +
                    (_cameraPosition.HasValue
                        ? $"({_cameraPosition.Value.X:F2},{_cameraPosition.Value.Y:F2},{_cameraPosition.Value.Z:F2})"
                        : "null"));
                int listed = 0;
                foreach (var list in _mirrorFacesByChunk.Values)
                {
                    foreach (var face in list)
                    {
                        if (listed++ >= 16) break;
                        string extra = string.Empty;
                        if (_cameraPosition.HasValue && _viewProjection.HasValue)
                        {
                            var camera = _cameraPosition.Value;
                            double cx = face.BlockPosition.X + 0.5 + face.Normal.X * 0.501;
                            double cy = face.BlockPosition.Y + 0.5 + face.Normal.Y * 0.501;
                            double cz = face.BlockPosition.Z + 0.5 + face.Normal.Z * 0.501;
                            float facing = (float)((camera.X - cx) * face.Normal.X
                                + (camera.Y - cy) * face.Normal.Y + (camera.Z - cz) * face.Normal.Z);
                            var local = new Vector3((float)(cx - _renderOriginX),
                                (float)(cy - _renderOriginY), (float)(cz - _renderOriginZ));
                            bool visible = TryProjectMirrorUv(_viewProjection.Value, local, out var uv);
                            extra = $" facing={facing:F2} onScreen={visible}" +
                                (visible ? $" uv=({uv.X:F2},{uv.Y:F2})" : string.Empty);
                        }
                        sb.AppendLine($"face cell=({face.BlockPosition.X},{face.BlockPosition.Y},{face.BlockPosition.Z}) " +
                            $"dir={face.FaceDirection}{extra}");
                    }
                    if (listed >= 16) break;
                }
                if (_viewProjection.HasValue && _mirrorCandidates.Count > 0)
                {
                    var mirrorVp = _viewProjection.Value;
                    for (int i = 0; i < selectedFaceCount && i < _mirrorCandidates.Count; i++)
                    {
                        var face = _mirrorCandidates[i].Face;
                        var cam = BuildReflectedCamera(face, mirrorVp);
                        if (!cam.HasValue)
                        {
                            sb.AppendLine($"[{i}] cell=({face.BlockPosition.X},{face.BlockPosition.Y},{face.BlockPosition.Z}) dir={face.FaceDirection} camera=FAILED");
                            continue;
                        }
                        var c = cam.Value;
                        var normal = new Vector3((float)face.Normal.X, (float)face.Normal.Y, (float)face.Normal.Z);
                        sb.AppendLine($"[{i}] cell=({face.BlockPosition.X},{face.BlockPosition.Y},{face.BlockPosition.Z}) dir={face.FaceDirection} " +
                            $"camPos=({c.Position.X:F2},{c.Position.Y:F2},{c.Position.Z:F2}) forwardDotNormal={Vector3.Dot(c.Forward, normal):F3} " +
                            $"forward=({c.Forward.X:F2},{c.Forward.Y:F2},{c.Forward.Z:F2})");
                        ExtractFrustumPlanes(c.ViewProjection);
                        int survivors = 0;
                        foreach (var draw in _drawCommands)
                            if (DrawEntryInFrustum(draw)) survivors++;
                        sb.AppendLine($"    reflectedFrustumDraws={survivors}/{_drawCommands.Count}");
                        // Where does the mirror face itself land in the reflected view? If these
                        // coordinates are outside 0..1 the composite samples nothing.
                        var n = new Vector3((float)face.Normal.X, (float)face.Normal.Y, (float)face.Normal.Z);
                        var planePt = new Vector3(
                            (float)(face.BlockPosition.X - _renderOriginX) + 0.5f + n.X * 0.501f,
                            (float)(face.BlockPosition.Y - _renderOriginY) + 0.5f + n.Y * 0.501f,
                            (float)(face.BlockPosition.Z - _renderOriginZ) + 0.5f + n.Z * 0.501f);
                        GetFaceAxes(face.FaceDirection, out var uAxis, out var vAxis);
                        sb.Append("    surfaceUv=");
                        for (int corner = 0; corner < 5; corner++)
                        {
                            float u = corner switch { 0 => -0.5f, 1 => 0.5f, 2 => -0.5f, 3 => 0.5f, _ => 0f };
                            float v = corner switch { 0 => -0.5f, 1 => -0.5f, 2 => 0.5f, 3 => 0.5f, _ => 0f };
                            var p = planePt + uAxis * u + vAxis * v;
                            sb.Append(TryProjectMirrorUv(c.SampleViewProjection, p, out var puv)
                                ? $"({puv.X:F2},{puv.Y:F2}) "
                                : "off ");
                        }
                        sb.AppendLine();
                        ExtractFrustumPlanes(mirrorVp);
                    }
                }
                // Append instead of overwrite so a brief "looking at the mirror" sample survives
                // later snapshots taken while facing away.
                string logPath = UserDataPaths.GetLogFilePath("mirror-debug.txt");
                string header = $"--- {DateTime.Now:HH:mm:ss} t={_mirrorDebugClock.ElapsedMilliseconds}ms ---{Environment.NewLine}";
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 32 * 1024)
                    File.WriteAllText(logPath, header + sb);
                else
                    File.AppendAllText(logPath, header + sb);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(UserDataPaths.GetLogFilePath("mirror-debug.txt"), "diagnostics failed: " + ex); } catch { }
            }
        }

        private void UpdateMirrorCandidates()
        {
            _mirrorCandidates.Clear();
            if (GetMirrorReflectionMode(_hud.FancyReflections) != MirrorReflectionMode.FancyPlanar
                || !_cameraPosition.HasValue || !_viewProjection.HasValue) return;

            var camera = _cameraPosition.Value;
            var viewProjection = _viewProjection.Value;
            foreach (var faceList in _mirrorFacesByChunk.Values)
            {
                foreach (var face in faceList)
                {
                    double centerX = face.BlockPosition.X + 0.5 + face.Normal.X * 0.501;
                    double centerY = face.BlockPosition.Y + 0.5 + face.Normal.Y * 0.501;
                    double centerZ = face.BlockPosition.Z + 0.5 + face.Normal.Z * 0.501;
                    float toCameraX = (float)(camera.X - centerX);
                    float toCameraY = (float)(camera.Y - centerY);
                    float toCameraZ = (float)(camera.Z - centerZ);
                    float facing = (float)face.Normal.X * toCameraX
                        + (float)face.Normal.Y * toCameraY + (float)face.Normal.Z * toCameraZ;
                    if (facing <= 0f) continue;

                    var local = new Vector3(
                        (float)(centerX - _renderOriginX),
                        (float)(centerY - _renderOriginY),
                        (float)(centerZ - _renderOriginZ));
                    if (!TryProjectMirrorUv(viewProjection, local, out _)) continue;

                    float distanceSquared = toCameraX * toCameraX + toCameraY * toCameraY + toCameraZ * toCameraZ;
                    AddFancyMirrorCandidate(face, distanceSquared);
                }
            }

        }

        private void AddFancyMirrorCandidate(MirrorFaceDescriptor face, float distanceSquared)
        {
            if (_mirrorCandidates.Count == FancyMirrorFaceBudget
                && distanceSquared >= _mirrorCandidates[^1].DistanceSquared) return;
            if (_mirrorCandidates.Count == FancyMirrorFaceBudget)
                _mirrorCandidates[^1] = (face, distanceSquared);
            else
                _mirrorCandidates.Add((face, distanceSquared));
            _mirrorCandidates.Sort(static (a, b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
        }
    }
}
