using System;
using System.Collections.Generic;
using System.Numerics;
using Veldrid;
using Veldrid.SPIRV;

namespace Cubuild.Renderer
{
    public sealed partial class VeldridRenderer
    {
        private const int FancyMirrorFaceBudget = 3;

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
    vec4 mirrorOptions; // x = fancy mode, y = selected fancy face count
    vec4 fancyFaces[3]; // relative block xyz, encoded face direction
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

    vec3 reflectedColor = screenSample(samplePoint, reflected, 6.0);
    if (fancyFace) {
        // A capped, three-face multi-tap refinement stands in for the future planar-camera pass.
        // Every other visible face stays on the one-sample path; out-of-screen taps fail to fog.
        vec3 nearTap = screenSample(samplePoint, reflected, 3.0);
        vec3 farTap = screenSample(samplePoint, reflected, 11.0);
        reflectedColor = (nearTap + reflectedColor * 2.0 + farTap) * 0.25;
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
                && (scaled || _mirrorWorldFramebuffer != null)) return;

            DisposeMirrorTargets();
            var factory = _gd.ResourceFactory;
            _mirrorSceneTexture = factory.CreateTexture(TextureDescription.Texture2D(width, height, 1, 1,
                colorFormat, TextureUsage.Sampled));
            _mirrorSceneView = factory.CreateTextureView(_mirrorSceneTexture);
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

            // This copy is captured before any mirror overlay, so mirrors never sample one another.
            commandList.CopyTexture(source, _mirrorSceneTexture);
            UpdateMirrorSettings();
            _gd.UpdateBuffer(_mirrorSettingsBuffer!, 0, _mirrorSettings);
            DrawWorldPass(commandList, _mirrorDrawCommands, _indirectScratch, _mirrorPipeline, ref _mirrorCullData);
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

        private void UpdateMirrorSettings()
        {
            Array.Clear(_mirrorSettings);
            if (!_hud.FancyReflections || !_cameraPosition.HasValue || !_viewProjection.HasValue) return;

            _mirrorCandidates.Clear();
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

            if (_mirrorCandidates.Count == 0) return;
            int selected = _mirrorCandidates.Count;
            _mirrorSettings[0] = 1f;
            _mirrorSettings[1] = selected;
            for (int i = 0; i < selected; i++)
            {
                var face = _mirrorCandidates[i].Face;
                int offset = 4 + i * 4;
                _mirrorSettings[offset] = (float)(face.BlockPosition.X - _renderOriginX);
                _mirrorSettings[offset + 1] = (float)(face.BlockPosition.Y - _renderOriginY);
                _mirrorSettings[offset + 2] = (float)(face.BlockPosition.Z - _renderOriginZ);
                _mirrorSettings[offset + 3] = face.FaceDirection;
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
