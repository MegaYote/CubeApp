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
#extension GL_EXT_control_flow_attributes : require
layout(location=0) in vec2 vLocalUV;
layout(location=2) in vec4 vColor;
layout(location=3) in vec3 vWorldPos;
layout(location=6) flat in uint vFaceDirection;
layout(set=0, binding=0) uniform ProjectionView {
    mat4 projView;
    ivec4 renderOrigin;
    vec4 mirrorAnim;   // x = seconds, advances every frame
    vec4 mirrorWander; // xyz = wandering virtual eye, advances every frame
};
layout(location=0) out vec4 outColor;

vec3 normalForFace(uint direction) {
    if (direction == 1u) return vec3(1.0, 0.0, 0.0);
    if (direction == 2u) return vec3(-1.0, 0.0, 0.0);
    if (direction == 3u) return vec3(0.0, 1.0, 0.0);
    if (direction == 4u) return vec3(0.0, -1.0, 0.0);
    if (direction == 5u) return vec3(0.0, 0.0, 1.0);
    return vec3(0.0, 0.0, -1.0);
}
float hash13(vec3 p) {
    return fract(sin(dot(p, vec3(12.9898, 78.233, 37.719))) * 43758.5453);
}
vec3 hueShift(vec3 color, float angle) {
    const vec3 axis = vec3(0.5773502691896258);
    float c = cos(angle);
    return color * c + cross(axis, color) * sin(angle) + axis * dot(axis, color) * (1.0 - c);
}
vec3 discoPalette(vec3 base, float hue) {
    vec3 shifted = hueShift(base, hue);
    float luma = dot(shifted, vec3(0.299, 0.587, 0.114));
    return clamp(mix(vec3(luma), shifted, 1.4), 0.0, 1.0);
}
float discoFractal(vec2 uv, float time) {
    float ang = time * 0.23;
    vec2 c = vec2(0.7885 * cos(ang * 1.3 + 1.1), 0.7885 * sin(ang * 0.9));
    vec2 z = uv;
    float steps = 0.0;
    [[loop]] for (int i = 0; i < 8; i++) {
        z = vec2(z.x * z.x - z.y * z.y, 2.0 * z.x * z.y) + c;
        if (dot(z, z) > 8.0) break;
        steps += 1.0;
    }
    return steps / 8.0;
}
float metaball(vec2 p, vec2 center, float radius) {
    vec2 d = p - center;
    return (radius * radius) / max(dot(d, d), 0.0008);
}
void main() {
    if (vColor.a > -250.0) discard;
    float t = mirrorAnim.x;
    vec3 normal = normalForFace(vFaceDirection);
    float seed = hash13(floor(vWorldPos + normal * 0.5));

    // Always-on drift: time and the wandering eye change every frame, independent of the camera.
    vec2 p = fract(vLocalUV) * 2.0 - 1.0;
    p += mirrorWander.xy * 0.07 + vec2(mirrorWander.z * 0.03);
    float a = t * 0.27 + seed * 6.2831853;
    float ca = cos(a), sa = sin(a);
    p = mat2(ca, sa, -sa, ca) * p;

    // Domain-warped swirl field: folds, rings, and bands keep curling through each other.
    vec2 q = p;
    q += 0.45 * vec2(sin(q.y * 3.1 + t * 1.3 + seed * 5.0),
                     cos(q.x * 2.9 - t * 1.1 + seed));
    q += 0.24 * vec2(sin(q.y * 6.3 - t * 0.9), cos(q.x * 5.7 + t * 1.7));
    float angle = atan(q.y, q.x);
    float swirl = sin(length(q) * 8.0 - t * 2.5 + angle * 3.0 + seed * 6.0);
    float bands = sin(q.x * 9.0 + sin(q.y * 5.0 + t * 1.2) * 2.0 - t * 1.6);
    float plasma = 0.5 + 0.5 * sin(swirl * 2.0 + bands * 1.5 + t * 0.8);

    // Metaball globs merge and split on their own clock.
    vec2 c1 = vec2(sin(t * 0.83 + seed * 4.0), cos(t * 0.61)) * 0.62;
    vec2 c2 = vec2(cos(t * 0.57 + 1.7), sin(t * 0.91 + seed * 2.0)) * 0.55;
    vec2 c3 = vec2(sin(t * 0.71 + 3.2), cos(t * 0.77 + seed)) * 0.70;
    vec2 c4 = vec2(cos(t * 1.07 + seed * 1.3), sin(t * 0.65 + 2.4)) * 0.48;
    float m = metaball(q, c1, 0.42) + metaball(q, c2, 0.36)
            + metaball(q, c3, 0.40) + metaball(q, c4, 0.32);
    float globs = smoothstep(0.85, 1.9, m);

    // Two morphing Julia layers give the moving filigree.
    float f1 = discoFractal(q * 1.35 + vec2(t * 0.04, -t * 0.03), t);
    float f2 = discoFractal(q * 2.1 + vec2(cos(t * 0.21), sin(t * 0.17)), t * 0.8 + 2.0);

    float hue = t * 0.42 + seed * 3.0 + plasma * 1.2 + globs * 0.7 + f1 * 2.5;
    vec3 pal1 = 0.5 + 0.5 * cos(vec3(0.0, 2.1, 4.2) + hue);
    vec3 pal2 = 0.5 + 0.5 * cos(vec3(1.0, 3.3, 5.1) - hue * 0.8 + 1.0);
    vec3 col = mix(pal1, pal2, clamp(q.y * 0.5 + 0.5 + swirl * 0.12, 0.0, 1.0));
    col = discoPalette(col, hue * 0.8);
    col = mix(col, vec3(1.0, 0.12, 0.85), globs * 0.55);
    col += vec3(0.80, 1.0, 1.0) * pow(f1, 1.5) * 0.55;
    col += vec3(1.0, 0.65, 0.20) * pow(f2, 2.0) * 0.35;
    col *= 0.70 + 0.50 * plasma;
    col *= 0.88 + 0.12 * sin(t * 1.5 + seed * 4.0);
    outColor = vec4(clamp(col, 0.0, 1.0), 1.0);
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
            uint planarWidth = Math.Max(PlanarMirrorMinSize, width / PlanarMirrorResolutionDivisor);
            uint planarHeight = Math.Max(PlanarMirrorMinSize, height / PlanarMirrorResolutionDivisor);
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
            // Disco Block faces are shaded directly by the main world pass, which owns the
            // per-frame clock (FogParams.fogColor.w). Redrawing them here would stack a second,
            // differently timed pattern on top, so this pass only refreshes diagnostics.
            if (!HasMirrorFaces || _drawCommands.Count == 0) return;
            UpdateMirrorCandidates();
            WriteMirrorDiagnostics(scaled, ClampFancyMirrorFaceCount(_mirrorCandidates.Count));
            DiscoLog("mirror pass skipped; disco shaded in main pass");
        }

        private void DrawMirrorCameraScene(CommandList commandList)
        {
            // Deliberately render only the scene passes here. This method never calls the mirror
            // compositor, so mirror surfaces in the reflected view stay ordinary base material.
            RecordMirrorSky(commandList);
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

        private void RecordMirrorSky(CommandList commandList)
        {
            if (_skyPipeline == null || _skyFogSet == null) return;
            float aspect = (float)_sc.Framebuffer.Width / _sc.Framebuffer.Height;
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
