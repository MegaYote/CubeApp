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

        private const uint PlanarMirrorSampleSize = 16;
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
            public Matrix4x4 ViewProjection { get; }
            public Matrix4x4 SkyViewProjection { get; }
            public Vector4 CropBounds { get; }

            public ReflectedCamera(Vector3 position, Vector3 forward, Vector3 right, Vector3 up,
                Matrix4x4 viewProjection, Matrix4x4 skyViewProjection, Vector4 cropBounds)
            {
                Position = position;
                Forward = forward;
                Right = right;
                Up = up;
                ViewProjection = viewProjection;
                SkyViewProjection = skyViewProjection;
                CropBounds = cropBounds;
            }
        }

        internal static MirrorReflectionMode GetMirrorReflectionMode(bool fancyReflections) =>
            fancyReflections ? MirrorReflectionMode.FancyPlanar : MirrorReflectionMode.BasicScreenSpace;

        internal static int ClampFancyMirrorFaceCount(int candidateCount) =>
            Math.Clamp(candidateCount, 0, FancyMirrorFaceBudget);

        private readonly struct MirrorFaceDescriptor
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
        private bool HasMirrorFaces => _mirrorFacesByChunk.Count != 0;

        private static MirrorFaceDescriptor[] BuildMirrorFaceDescriptors(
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
    vec4 mirrorOptions; // x = planar reflection, y = face count, z = only selected face
    vec4 fancyFaces[3]; // relative block xyz, encoded face direction
    mat4 reflectedProjView;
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
vec3 screenSample(vec3 point, vec3 ray, float distanceAlongRay) {
    vec4 clip = projView * vec4(point + ray * distanceAlongRay, 1.0);
    if (clip.w <= 0.0001) return fogColor.rgb;
    vec2 uv = clip.xy / clip.w * 0.5 + 0.5;
    uv.y = 1.0 - uv.y;
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0) return fogColor.rgb;
    return texture(sampler2D(uMirrorScene, uMirrorSampler), uv).rgb;
}
void main() {
    // The main opaque pass paints the normal atlas tile first; this pass only overlays mirror faces.
    if (vColor.a > -250.0) discard;
    vec3 normal = normalForFace(vFaceDirection);
    vec3 incident = normalize(vWorldPos - cameraPos.xyz);
    vec3 reflected = reflect(incident, normal);

    // Quantize the reflection lookup to the same 16x16 texel grid as a block tile. The
    // mirror's base atlas and the scene sampler both use nearest filtering.
    vec2 uv = fract(vLocalUV);
    vec2 texelCenter = (floor(uv * 16.0) + 0.5) / 16.0;
    vec3 samplePoint = vWorldPos
        + (texelCenter.x - uv.x) * faceUForDirection(vFaceDirection)
        + (texelCenter.y - uv.y) * faceVForDirection(vFaceDirection)
        + normal * 0.002;

    bool fancyFace = false;
    if (mirrorOptions.x > 0.5) {
        ivec3 cell = ivec3(floor(vWorldPos - normal * 0.5001));
        int selectedCount = clamp(int(mirrorOptions.y + 0.5), 0, 3);
        for (int i = 0; i < selectedCount; i++) {
            if (all(equal(cell, ivec3(round(fancyFaces[i].xyz))))
                && int(round(fancyFaces[i].w)) == int(vFaceDirection)) {
                fancyFace = true;
                break;
            }
        }
    }

    if (mirrorOptions.z > 0.5 && !fancyFace) discard;
    vec3 reflectedColor;
    if (fancyFace) {
        // Project the exact 16x16 face sample through the reflected camera and use that
        // camera's low-resolution render. This is a planar reflection, not an SSR refinement.
        vec4 reflectionClip = reflectedProjView * vec4(samplePoint, 1.0);
        if (reflectionClip.w <= 0.0001) {
            reflectedColor = fogColor.rgb;
        } else {
            vec2 reflectionUv = reflectionClip.xy / reflectionClip.w * 0.5 + 0.5;
            reflectionUv.y = 1.0 - reflectionUv.y;
            if (reflectionUv.x < 0.0 || reflectionUv.x > 1.0
                || reflectionUv.y < 0.0 || reflectionUv.y > 1.0) {
                reflectedColor = fogColor.rgb;
            } else {
                reflectedColor = texture(sampler2D(uMirrorScene, uMirrorSampler), reflectionUv).rgb;
            }
        }
    } else {
        reflectedColor = screenSample(samplePoint, reflected, 6.0);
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
                new ResourceLayoutElementDescription("MirrorSettings", ResourceKind.UniformBuffer, ShaderStages.Fragment)));
            _mirrorSceneSampler = factory.CreateSampler(SamplerDescription.Point);
            _mirrorSettingsBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(_mirrorSettings.Length * sizeof(float)), BufferUsage.UniformBuffer | BufferUsage.Dynamic));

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
        }

        private void EnsureMirrorTargets(uint width, uint height, PixelFormat colorFormat,
            PixelFormat depthFormat, bool scaled)
        {
            if (_mirrorTargetWidth == width && _mirrorTargetHeight == height
                && _mirrorTargetFormat == colorFormat && _mirrorSceneTexture != null
                && (scaled || _mirrorWorldFramebuffer != null)
                && _mirrorPlanarFramebuffer != null && _mirrorPlanarSet != null) return;

            DisposeMirrorTargets();
            var factory = _gd.ResourceFactory;
            _mirrorSceneTexture = factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1,
                colorFormat, TextureUsage.Sampled));
            _mirrorSceneView = factory.CreateTextureView(_mirrorSceneTexture);
            _mirrorPlanarColorTexture = factory.CreateTexture(TextureDescription.Texture2D(
                PlanarMirrorSampleSize, PlanarMirrorSampleSize, 1, 1, colorFormat,
                TextureUsage.RenderTarget | TextureUsage.Sampled));
            _mirrorPlanarDepthTexture = factory.CreateTexture(TextureDescription.Texture2D(
                PlanarMirrorSampleSize, PlanarMirrorSampleSize, 1, 1, depthFormat, TextureUsage.DepthStencil));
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
            _mirrorTargetFormat = colorFormat;
            if (_mirrorSceneLayout != null && _mirrorSceneSampler != null && _mirrorSettingsBuffer != null)
            {
                _mirrorSceneSet = factory.CreateResourceSet(new ResourceSetDescription(
                    _mirrorSceneLayout, _mirrorSceneView, _mirrorSceneSampler, _mirrorSettingsBuffer));
                _mirrorPlanarSet = factory.CreateResourceSet(new ResourceSetDescription(
                    _mirrorSceneLayout, _mirrorPlanarView, _mirrorSceneSampler, _mirrorSettingsBuffer));
            }
            if (_blitLayout != null)
            {
                var blitSampler = _pixelatedUpscale ? _blitSamplerNearest : _blitSamplerLinear;
                _mirrorBlitResourceSet = factory.CreateResourceSet(new ResourceSetDescription(
                    _blitLayout, _mirrorSceneView, blitSampler));
            }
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
            _activeMirrorTextureSet = null;
        }

        private void DrawMirrorReflections(CommandList commandList, bool scaled)
        {
            if (!HasMirrorFaces || _mirrorPipeline == null || _mirrorSceneSet == null
                || _mirrorSceneTexture == null || _drawCommands.Count == 0) return;

            Texture? source = scaled ? _scaleColorTexture : _mirrorWorldColorTexture;
            if (source == null) return;

            _mirrorDrawCommands.Clear();
            foreach (var draw in _drawCommands)
                if (_mirrorFacesByChunk.ContainsKey(draw.Coord)) _mirrorDrawCommands.Add(draw);
            if (_mirrorDrawCommands.Count == 0) return;

            UpdateMirrorCandidates();

            // This copy is captured before any mirror overlay, so mirrors never sample one another.
            commandList.CopyTexture(source, _mirrorSceneTexture);
            Array.Clear(_mirrorSettings);
            commandList.UpdateBuffer(_mirrorSettingsBuffer!, 0, _mirrorSettings);
            _activeMirrorTextureSet = _mirrorSceneSet;
            commandList.SetFramebuffer(scaled ? _scaleFramebuffer! : _mirrorWorldFramebuffer!);
            commandList.SetFullViewport(0);
            DrawWorldPass(commandList, _mirrorDrawCommands, _indirectScratch, _mirrorPipeline, ref _mirrorCullData);

            int selectedFaceCount = ClampFancyMirrorFaceCount(_mirrorCandidates.Count);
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

            for (int i = 0; i < selectedFaceCount; i++)
            {
                var candidate = _mirrorCandidates[i].Face;
                _renderCameraPosition = originalRenderCameraPosition;
                var camera = BuildReflectedCamera(candidate, originalViewProjection);
                if (!camera.HasValue) continue;

                commandList.SetFramebuffer(_mirrorPlanarFramebuffer);
                commandList.SetFullViewport(0);
                commandList.ClearColorTarget(0, new RgbaFloat(_fogParams[0], _fogParams[1], _fogParams[2], 1f));
                commandList.ClearDepthStencil(1f);

                SetMirrorCameraUniforms(commandList, camera.Value.ViewProjection, camera.Value.Position,
                    camera.Value.Forward, camera.Value.Right, camera.Value.Up, camera.Value.SkyViewProjection);
                DrawMirrorCameraScene(commandList, camera.Value.CropBounds);

                Array.Copy(originalFog, _fogParams, _fogParams.Length);
                SetMirrorCameraUniforms(commandList, originalViewProjection, originalRenderCameraPosition,
                    originalSkyForward, originalSkyRight, originalSkyUp, originalSkyMatrix);
                commandList.SetFramebuffer(scaled ? _scaleFramebuffer! : _mirrorWorldFramebuffer!);
                commandList.SetFullViewport(0);
                WriteMirrorSettings(commandList, candidate, camera.Value.ViewProjection, true);
                _activeMirrorTextureSet = _mirrorPlanarSet;
                DrawWorldPass(commandList, _mirrorDrawCommands, _indirectScratch, _mirrorPipeline, ref _mirrorCullData);
            }

            // Camera uniforms and culling state are restored before each screen-space composite.
            _activeMirrorTextureSet = _mirrorSceneSet;
        }

        private void DrawMirrorCameraScene(CommandList commandList, Vector4 cropBounds)
        {
            // Deliberately render only the scene passes here. This method never calls the mirror
            // compositor, so mirror surfaces in the reflected view stay ordinary base material.
            RecordMirrorSky(commandList, cropBounds);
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

        private void RecordMirrorSky(CommandList commandList, Vector4 cropBounds)
        {
            if (_skyPipeline == null || _skyFogSet == null) return;
            float aspect = (float)_sc.Framebuffer.Width / _sc.Framebuffer.Height;
            var v = _skyVertexScratch;
            float left = cropBounds.X, bottom = cropBounds.Y, right = cropBounds.Z, top = cropBounds.W;
            SetSkyVertex(v, 0, -1f, -1f, BuildSkyRay(left, bottom, aspect));
            SetSkyVertex(v, 1, 1f, -1f, BuildSkyRay(right, bottom, aspect));
            SetSkyVertex(v, 2, 1f, 1f, BuildSkyRay(right, top, aspect));
            SetSkyVertex(v, 3, -1f, 1f, BuildSkyRay(left, top, aspect));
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
            };
            commandList.UpdateBuffer(_projViewBuffer, 0, ref projectionView);
        }

        private void WriteMirrorSettings(CommandList commandList, MirrorFaceDescriptor face,
            Matrix4x4 reflectedViewProjection, bool onlySelectedFace)
        {
            Array.Clear(_mirrorSettings);
            _mirrorSettings[0] = 1f;
            _mirrorSettings[1] = 1f;
            _mirrorSettings[2] = onlySelectedFace ? 1f : 0f;
            _mirrorSettings[4] = (float)(face.BlockPosition.X - _renderOriginX);
            _mirrorSettings[5] = (float)(face.BlockPosition.Y - _renderOriginY);
            _mirrorSettings[6] = (float)(face.BlockPosition.Z - _renderOriginZ);
            _mirrorSettings[7] = face.FaceDirection;
            CopyMatrixToSettings(reflectedViewProjection, _mirrorSettings, 16);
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
            var cropBounds = GetMirrorFaceCropBounds(face, planePoint, normal, viewProjection);
            var crop = CreateMirrorCropMatrix(cropBounds);
            viewProjection *= crop;
            var skyView = view;
            skyView.M41 = 0f;
            skyView.M42 = 0f;
            skyView.M43 = 0f;
            var skyViewProjection = skyView * projection * crop;

            var reflectedForward = Vector3.Normalize(Vector3.TransformNormal(-Vector3.UnitZ, reflectedInverseView));
            var reflectedRight = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitX, reflectedInverseView));
            var reflectedUp = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, reflectedInverseView));
            return new ReflectedCamera(cameraPosition, reflectedForward, reflectedRight, reflectedUp,
                viewProjection, skyViewProjection, cropBounds);
        }

        private static Vector4 GetMirrorFaceCropBounds(MirrorFaceDescriptor face, Vector3 planePoint,
            Vector3 normal, Matrix4x4 viewProjection)
        {
            GetMirrorFaceAxes(face.FaceDirection, out var uAxis, out var vAxis);
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            for (int corner = 0; corner < 4; corner++)
            {
                float u = (corner & 1) == 0 ? -0.5f : 0.5f;
                float v = (corner & 2) == 0 ? -0.5f : 0.5f;
                var point = planePoint + uAxis * u + vAxis * v + normal * 0.001f;
                var clip = Vector4.Transform(new Vector4(point, 1f), viewProjection);
                if (clip.W <= 1e-4f) return new Vector4(-1f, -1f, 1f, 1f);
                float x = clip.X / clip.W, y = clip.Y / clip.W;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            if (maxX - minX < 1e-4f || maxY - minY < 1e-4f)
                return new Vector4(-1f, -1f, 1f, 1f);
            return new Vector4(minX, minY, maxX, maxY);
        }

        private static Matrix4x4 CreateMirrorCropMatrix(Vector4 bounds)
        {
            float width = Math.Max(1e-4f, bounds.Z - bounds.X);
            float height = Math.Max(1e-4f, bounds.W - bounds.Y);
            var crop = Matrix4x4.Identity;
            crop.M11 = 2f / width;
            crop.M22 = 2f / height;
            crop.M41 = -(bounds.Z + bounds.X) / width;
            crop.M42 = -(bounds.W + bounds.Y) / height;
            return crop;
        }

        private static void GetMirrorFaceAxes(uint direction, out Vector3 uAxis, out Vector3 vAxis)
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

                    var local = new Vector4(
                        (float)(centerX - _renderOriginX),
                        (float)(centerY - _renderOriginY),
                        (float)(centerZ - _renderOriginZ), 1f);
                    var clip = Vector4.Transform(local, viewProjection);
                    if (clip.W <= 0.001f || Math.Abs(clip.X) > clip.W
                        || Math.Abs(clip.Y) > clip.W || clip.Z < 0f || clip.Z > clip.W) continue;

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
