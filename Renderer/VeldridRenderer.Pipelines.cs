using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;
using Veldrid;
using Veldrid.SPIRV;

namespace Cubuild.Renderer
{
    public sealed partial class VeldridRenderer : IRenderer, IDisposable
    {
        /// <summary>
        /// Builds the same per-face UV basis used by the world chunk mesher. The old cube
        /// vertex order assigned one generic 0..1 quad to all six faces, which mirrored some
        /// sides and flipped top/bottom texture orientation compared with placed blocks.
        /// </summary>
        private static float[] WorldAlignedCubeFaceUvs(float[] vertices, Point3D normal, float uvMax)
        {
            var uvs = new float[8];
            if (!TryGetCubuildFaceAxes(normal, out var uAxis, out var vAxis))
                return new float[] { 0f, 0f, uvMax, 0f, uvMax, uvMax, 0f, uvMax };

            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            for (int c = 0; c < 4; c++)
            {
                double x = vertices[c * 3], y = vertices[c * 3 + 1], z = vertices[c * 3 + 2];
                double u = x * uAxis.X + y * uAxis.Y + z * uAxis.Z;
                double v = x * vAxis.X + y * vAxis.Y + z * vAxis.Z;
                minU = Math.Min(minU, u); maxU = Math.Max(maxU, u);
                minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
            }

            double spanU = Math.Max(1e-9, maxU - minU);
            double spanV = Math.Max(1e-9, maxV - minV);
            for (int c = 0; c < 4; c++)
            {
                double x = vertices[c * 3], y = vertices[c * 3 + 1], z = vertices[c * 3 + 2];
                double u = (x * uAxis.X + y * uAxis.Y + z * uAxis.Z - minU) / spanU;
                double v = (x * vAxis.X + y * vAxis.Y + z * vAxis.Z - minV) / spanV;
                uvs[c * 2] = (float)Math.Clamp(u, 0.0, uvMax);
                uvs[c * 2 + 1] = (float)Math.Clamp(v, 0.0, uvMax);
            }
            return uvs;
        }

        private void CreatePipeline()
        {
            var factory = _gd.ResourceFactory;
            // Packed chunk vertex format (36 bytes): the vertex shader decodes
            // the packed fields into fragment inputs, including the per-face biome grass tint bit.
            //   aPosition  : chunk-local Float3 (12 bytes)
            //   aPack1     : du/dv as 8.8 fixed point (uint16 each)
            //   aPack2     : tile rect as 4x uint8 ATLAS TEXELS (x,y,w,h)
            //   aPack3     : directionalShade(8) | alphaByte(8) | alphaMode(2) | hillsTint(1)
            //                | skyLight(4) | blockLight(4) | faceDirection(3) | pad(2)
            //   aOrigin    : integer world anchor (12 bytes), subtracted from render origin in GLSL
            //                alphaMode 0 = real alpha (opaque/water), 1 = glass frame (-100
            //                sentinel), 2 = translucent glass tint (-200 sentinel).
            // Atlas size is baked in (atlas loads before CreatePipeline) so the texel decode is exact.
            string vsCode = $@"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in uint aPack1;
layout(location=2) in uint aPack2;
layout(location=3) in uint aPack3;
layout(location=4) in ivec3 aOrigin;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out vec3 vWorldPos;
layout(location=4) flat out uint vBiomeHillsGreenTint;
layout(location=5) flat out uint vLightPacked;
layout(location=6) flat out uint vFaceDirection;
layout(location=7) flat out uint vCustomAtlas;
// Absolute block cell (independent of the integer render origin, which jumps as the camera
// moves). The Disco Block seeds its per-face phase from this so the pattern never re-rolls.
layout(location=8) flat out ivec3 vAbsBlock;
layout(set=0, binding=0) uniform ProjectionView {{ mat4 projView; ivec4 renderOrigin; }};
const float ATLAS_INV_X = 1.0 / 256.0;
const float ATLAS_INV_Y = 1.0 / 256.0;
void main() {{
    // localUV: 8.8 fixed point (block units; fract() in the fragment shader tiles it).
    float du = float((aPack1 >> 16) & 0xFFFFu) / 256.0;
    float dv = float(aPack1 & 0xFFFFu) / 256.0;
    vLocalUV = vec2(du, dv);
    // tileRect: 4x uint8 atlas texel coords -> atlas UV space.
    float tx = float((aPack2 >> 24) & 0xFFu) * ATLAS_INV_X;
    float ty = float((aPack2 >> 16) & 0xFFu) * ATLAS_INV_Y;
    float tw = float((aPack2 >> 8) & 0xFFu) * ATLAS_INV_X;
    float th = float(aPack2 & 0xFFu) * ATLAS_INV_Y;
    vTileRect = vec4(tx, ty, tw, th);
    // color: shade(8) replicated to rgb, alpha decoded per alphaMode so the glass sentinels
    // (-100 regular frame, -200 translucent tint) survive exactly for the tint pass.
    float shade = float(aPack3 & 0xFFu) / 255.0;
    uint alphaByte = (aPack3 >> 8) & 0xFFu;
    uint mode = (aPack3 >> 16) & 0x3u;
    vBiomeHillsGreenTint = (aPack3 >> 18) & 0x1u;
    uint skyLight = (aPack3 >> 19) & 0xFu;
    uint blockLight = (aPack3 >> 23) & 0xFu;
    vLightPacked = skyLight | (blockLight << 4);
    vFaceDirection = (aPack3 >> 27) & 0x7u;
    vCustomAtlas = (aPack3 >> 30) & 0x3u;
    float alpha = mode == 0u ? float(alphaByte) / 255.0 : (mode == 1u ? -100.0 : (mode == {MirrorAlphaMode}u ? (alphaByte == {RealMirrorAlphaByte}u ? {RealMirrorAlphaSentinel.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} : {MirrorAlphaSentinel.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}) : -200.0));
    vColor = vec4(shade, shade, shade, alpha);
    vec3 relativePos = aPosition + vec3(aOrigin - renderOrigin.xyz);
    vWorldPos = relativePos;
    vAbsBlock = ivec3(floor(aPosition + vec3(aOrigin)));
    gl_Position = projView * vec4(relativePos, 1.0);
}}";

            string fsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(location=3) in vec3 vWorldPos;
layout(location=4) flat in uint vBiomeHillsGreenTint;
layout(location=5) flat in uint vLightPacked;
layout(location=6) flat in uint vFaceDirection;
layout(location=7) flat in uint vCustomAtlas;
layout(location=8) flat in ivec3 vAbsBlock; // absolute block cell (Disco Block phase seed)
layout(set=1, binding=0) uniform sampler2D uAtlas;
layout(set=2, binding=0) uniform FogParams {
    vec4 fogColor;   // rgb + pad
    vec2 fogRange;   // start, end
    vec2 lightParams; // sky-light scale, fullbright override
    vec4 cameraPos;  // xyz + pad
    vec4 hiddenCell; // xyz = mining cell (floor), w = 1 when a block is being hidden
    vec4 cloudShadowSun;       // xyz = sun direction, w = max attenuation
    vec4 cloudShadowScrollU;   // per-layer U scroll
    vec4 cloudShadowScrollV;   // per-layer V scroll
    vec4 cloudShadowAltitudes; // per-layer representative cloud altitude
    uvec4 cloudShadowRows[24];
    vec4 worldOrigin; // x/z = absolute render origin modulo cloud tile
};
layout(location=0) out vec4 outColor;
float lightBrightness(float level) {
    float t = clamp(level / 15.0, 0.0, 1.0);
    return t * t * t * 0.55 + t * 0.45;
}
float cloudMaskAt(ivec2 cell, int layer) {
    int x = (cell.x % 32 + 32) % 32;
    int z = (cell.y % 32 + 32) % 32;
    int row = layer * 32 + z;
    uint rowBits = cloudShadowRows[row / 4][row % 4];
    return float((rowBits >> uint(x)) & 1u);
}
float cloudMaskSample(vec2 uv, int layer) {
    // Interpolate cloud occupancy, but the caller evaluates it at the block center so the
    // resulting light level only changes in whole-block steps.
    vec2 coord = fract(uv) * 32.0 - 0.5;
    ivec2 base = ivec2(floor(coord));
    vec2 weight = fract(coord);
    float top = mix(cloudMaskAt(base, layer), cloudMaskAt(base + ivec2(1, 0), layer), weight.x);
    float bottom = mix(cloudMaskAt(base + ivec2(0, 1), layer), cloudMaskAt(base + ivec2(1, 1), layer), weight.x);
    return mix(top, bottom, weight.y);
}
vec3 cloudBlockCenter(vec3 worldPos, uint faceDirection) {
    // Mesh vertices lie on block boundaries. Move half a cell outward along the face normal
    // before flooring, matching the exposed neighbor cell from which the mesher samples light.
    vec3 faceNormal = vec3(0.0);
    if (faceDirection == 1u) faceNormal.x = 1.0;
    else if (faceDirection == 2u) faceNormal.x = -1.0;
    else if (faceDirection == 3u) faceNormal.y = 1.0;
    else if (faceDirection == 4u) faceNormal.y = -1.0;
    else if (faceDirection == 5u) faceNormal.z = 1.0;
    else if (faceDirection == 6u) faceNormal.z = -1.0;
    return floor(worldPos + faceNormal * 0.5) + vec3(0.5);
}
float cloudLayerCoverage(vec3 worldPos, uint faceDirection, int layer, float scrollU, float scrollV, float altitude) {
    vec3 blockCenter = cloudBlockCenter(worldPos, faceDirection);
    float verticalDistance = altitude - blockCenter.y;
    if (verticalDistance <= 0.0 || cloudShadowSun.w <= 0.001) return 0.0;
    float sunElevation = max(cloudShadowSun.y, 0.18);
    vec2 projected = blockCenter.xz + worldOrigin.xz + cloudShadowSun.xz * (verticalDistance / sunElevation);
    vec2 uv = projected / 256.0 + vec2(scrollU, scrollV);
    // Higher cloud decks cast progressively softer shadows: low 100%, mid 65%, high 35%.
    float layerWeight = layer == 0 ? 1.0 : (layer == 1 ? 0.65 : 0.35);
    return cloudMaskSample(uv, layer) * layerWeight;
}
float cloudShadowCoverage(vec3 worldPos, uint faceDirection) {
    float r = cloudLayerCoverage(worldPos, faceDirection, 0, cloudShadowScrollU.x, cloudShadowScrollV.x, cloudShadowAltitudes.x);
    float g = cloudLayerCoverage(worldPos, faceDirection, 1, cloudShadowScrollU.y, cloudShadowScrollV.y, cloudShadowAltitudes.y);
    float b = cloudLayerCoverage(worldPos, faceDirection, 2, cloudShadowScrollU.z, cloudShadowScrollV.z, cloudShadowAltitudes.z);
    return 1.0 - (1.0 - r) * (1.0 - g) * (1.0 - b);
}
float worldLight() {
    if (lightParams.y > 0.5) return 1.0;
    float skyLevel = float(vLightPacked & 0xFu);
    float shadowedSkyLevel = max(0.0, skyLevel - cloudShadowSun.w * cloudShadowCoverage(vWorldPos, vFaceDirection) * 15.0);
    float sky = lightBrightness(shadowedSkyLevel) * lightParams.x;
    float block = lightBrightness(float((vLightPacked >> 4) & 0xFu));
    return max(sky, block);
}
float discoHash(vec3 p) {
    return fract(sin(dot(p, vec3(12.9898, 78.233, 37.719))) * 43758.5453);
}
vec3 discoHueShift(vec3 color, float angle) {
    const vec3 axis = vec3(0.5773502691896258);
    float c = cos(angle);
    return color * c + cross(axis, color) * sin(angle) + axis * dot(axis, color) * (1.0 - c);
}
vec3 discoPalette(vec3 base, float hue) {
    vec3 shifted = discoHueShift(base, hue);
    float luma = dot(shifted, vec3(0.299, 0.587, 0.114));
    return clamp(mix(vec3(luma), shifted, 1.4), 0.0, 1.0);
}
float discoFractal(vec2 uv, float time) {
    float ang = time * 0.23;
    vec2 c = vec2(0.7885 * cos(ang * 1.3 + 1.1), 0.7885 * sin(ang * 0.9));
    vec2 z = uv;
    float steps = 0.0;
    for (int i = 0; i < 8; i++) {
        z = vec2(z.x * z.x - z.y * z.y, 2.0 * z.x * z.y) + c;
        if (dot(z, z) > 8.0) break;
        steps += 1.0;
    }
    return steps / 8.0;
}
float discoMetaball(vec2 p, vec2 center, float radius) {
    vec2 d = p - center;
    return (radius * radius) / max(dot(d, d), 0.0008);
}
// Autonomous Disco Block look: swirls, metaball globs and two morphing Julia layers, all
// driven purely by the clock so the surface keeps moving while the camera stands still.
vec3 discoColor(float time, vec2 localUv, ivec3 absBlock, uint faceDirection) {
    vec3 faceNormal = vec3(0.0, 0.0, -1.0);
    if (faceDirection == 1u) faceNormal = vec3(1.0, 0.0, 0.0);
    else if (faceDirection == 2u) faceNormal = vec3(-1.0, 0.0, 0.0);
    else if (faceDirection == 3u) faceNormal = vec3(0.0, 1.0, 0.0);
    else if (faceDirection == 4u) faceNormal = vec3(0.0, -1.0, 0.0);
    else if (faceDirection == 5u) faceNormal = vec3(0.0, 0.0, 1.0);
    // Per-block phase from the world cell, so neighbouring disco blocks differ.
    float seed = discoHash(vec3(absBlock) + faceNormal * 0.5);
    float t = time + seed * 11.0;

    // 16x16 texel grid per block face: sample the pattern at texel centres so the disco
    // surface keeps exactly the same pixel scale as every other 16x16 block texture.
    // cameraPos.w gates the filter (the Advanced Disco Mechanics setting): off = smooth.
    vec2 faceUv = fract(localUv);
    if (cameraPos.w > 0.5) {
        faceUv = (min(floor(faceUv * 16.0), 15.0) + 0.5) / 16.0;
    }
    vec2 p = faceUv * 2.0 - 1.0;
    float a = t * 0.27;
    float ca = cos(a), sa = sin(a);
    p = mat2(ca, sa, -sa, ca) * p;

    // Domain-warped swirl field: rings and bands keep folding through each other.
    vec2 q = p;
    q += 0.45 * vec2(sin(q.y * 3.1 + t * 1.3 + seed * 5.0), cos(q.x * 2.9 - t * 1.1 + seed));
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
    float m = discoMetaball(q, c1, 0.42) + discoMetaball(q, c2, 0.36)
            + discoMetaball(q, c3, 0.40) + discoMetaball(q, c4, 0.32);
    float globs = smoothstep(0.85, 1.9, m);

    // Two morphing Julia layers give the trippy filigree.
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
    return clamp(col, 0.0, 1.0);
}
void main() {
    // Discard the mining cell with a tiny epsilon past the boundary. Exact bounds let neighbor
    // boundary faces (float-precision fragments landing a hair outside the cell) survive and
    // z-fight the cube. 0.01 was still marginally visible - trying 0.002 (~0.13 px on a 16px
    // tile, should be invisible while still swallowing the surviving boundary sliver).
    if (hiddenCell.w > 0.5) {
        if (vWorldPos.x >= hiddenCell.x - 0.002 && vWorldPos.x <= hiddenCell.x + 1.002 &&
            vWorldPos.y >= hiddenCell.y - 0.002 && vWorldPos.y <= hiddenCell.y + 1.002 &&
            vWorldPos.z >= hiddenCell.z - 0.002 && vWorldPos.z <= hiddenCell.z + 1.002) {
            discard;
        }
    }
    // fract() tiles the same atlas tile regardless of how many blocks the face spans.
    vec2 atlasUV = fract(vLocalUV) * vTileRect.zw + vTileRect.xy;
    if (vCustomAtlas != 4u) atlasUV.x = (atlasUV.x + float(vCustomAtlas)) * 0.25;
    vec4 tex = texture(uAtlas, atlasUV);
    if (vCustomAtlas != 0u && tex.a < 0.5) discard;
    // Real mirror faces (sentinel -301) are skipped here: the planar reflection pass owns the
    // whole surface. Disco Block faces (sentinel -300) are shaded right here instead: this pass
    // is the one guaranteed to reach the screen, and fogColor.w carries a per-frame clock, so
    // the pattern animates on its own even when the camera never moves.
    if (vColor.a < -300.5) discard;
    if (vColor.a < -250.0) {
        vec3 disco = discoColor(fogColor.w, vLocalUV, vAbsBlock, vFaceDirection);
        // Stay bright regardless of scene light so the block never goes black at night.
        outColor = vec4(disco * (0.45 + 0.55 * clamp(worldLight(), 0.0, 1.0)), 1.0);
        return;
    }
    vec3 sampledRgb = tex.rgb;
    // The terrain grass tiles have green pixels whose green channel distinctly exceeds red/blue;
    // dirt pixels remain red/brown and therefore retain their exact atlas color.
    if (vBiomeHillsGreenTint != 0u && tex.g > tex.r * 1.2 && tex.g > tex.b * 1.2) {
        sampledRgb *= vec3(0.55, 0.76, 0.55);
    }
    // Block alpha (vColor.a) governs opacity - transparent tiles (water) are tinted by their
    // configured alpha; opaque blocks (alpha 1) sample the tile fully.
    float materialAlpha = vColor.a < -250.0 ? 1.0 : vColor.a;
    outColor = vec4(sampledRgb * vColor.rgb * worldLight(), materialAlpha);
    // Linear distance fog: fully fogged at fogRange.y, clear at fogRange.x.
    float dist = length(vWorldPos - cameraPos.xyz);
    float fog = clamp((fogRange.y - dist) / max(fogRange.y - fogRange.x, 1e-5), 0.0, 1.0);
    outColor.rgb = mix(fogColor.rgb, outColor.rgb, fog);
}";

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);

            var vsDesc = new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main");
            var fsDesc = new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main");

            // CreateFromSpirv cross-compiles the SPIR-V bytecode to the target backend's shading
            // language (HLSL for D3D11) internally. Calling factory.CreateShader directly with raw
            // SPIR-V bytes skips that translation and fails to compile on non-Vulkan backends.
            var shaders = factory.CreateFromSpirv(vsDesc, fsDesc);
            var vs = shaders[0];
            var fs = shaders[1];

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aPack1", VertexElementSemantic.TextureCoordinate, VertexElementFormat.UInt1),
                new VertexElementDescription("aPack2", VertexElementSemantic.TextureCoordinate, VertexElementFormat.UInt1),
                new VertexElementDescription("aPack3", VertexElementSemantic.TextureCoordinate, VertexElementFormat.UInt1),
                new VertexElementDescription("aOrigin", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Int3));

            var shaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { vs, fs });

            // create texture resource layout (set 1)
            _textureLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("uAtlas", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uAtlasSampler", ResourceKind.Sampler, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uCustomAtlas", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uCustomAtlasSampler", ResourceKind.Sampler, ShaderStages.Fragment)));

            // Distance fog and the packed cloud-shadow mask share set 2 across world pipelines.
            _fogLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("FogParams", ResourceKind.UniformBuffer, ShaderStages.Fragment)));
            _fogBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(_fogParams.Length * sizeof(float)), BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _fogSet = factory.CreateResourceSet(new ResourceSetDescription(_fogLayout, _fogBuffer));

            // Held-item Disco Block uniform (set 2) used by the held cube/slab fragment shaders.
            _heldDiscoLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("HeldDisco", ResourceKind.UniformBuffer, ShaderStages.Fragment)));
            _heldDiscoBuffer = factory.CreateBuffer(new BufferDescription(
                64, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _heldDiscoSet = factory.CreateResourceSet(new ResourceSetDescription(_heldDiscoLayout, _heldDiscoBuffer));

            var pipelineDesc = new GraphicsPipelineDescription()
            {
                // Alpha blend so blocks flagged transparent (water) tint see-through; opaque tiles
                // have alpha 1 so they look identical to the old override-blend behaviour.
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = shaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            };

            _pipeline = factory.CreateGraphicsPipeline(pipelineDesc);
            CreateMirrorPipeline(factory, vs, vertexLayout);

            // Cutout pass (cross plants + leaves): same vertex shader, but the fragment shader
            // DISCARDS texels below the alpha threshold instead of blending. Depth-write stays ON
            // (Cubuild's worldMaterialCutout: alphaTest 0.5, depthWrite true, DoubleSide), so when
            // the two quads of a cross plant overlap, the NEARER quad's depth occludes the FAR one
            // - no sorting or prepass needed. Culling is off for the billboard sprites.
            string cutoutFsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(location=3) in vec3 vWorldPos;
layout(location=4) flat in uint vBiomeHillsGreenTint;
layout(location=5) flat in uint vLightPacked;
layout(location=6) flat in uint vFaceDirection;
layout(location=7) flat in uint vCustomAtlas;
layout(set=1, binding=0) uniform sampler2D uAtlas;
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
layout(location=0) out vec4 outColor;
float lightBrightness(float level) {
    float t = clamp(level / 15.0, 0.0, 1.0);
    return t * t * t * 0.55 + t * 0.45;
}
float cloudMaskAt(ivec2 cell, int layer) {
    int x = (cell.x % 32 + 32) % 32;
    int z = (cell.y % 32 + 32) % 32;
    int row = layer * 32 + z;
    uint rowBits = cloudShadowRows[row / 4][row % 4];
    return float((rowBits >> uint(x)) & 1u);
}
float cloudMaskSample(vec2 uv, int layer) {
    vec2 coord = fract(uv) * 32.0 - 0.5;
    ivec2 base = ivec2(floor(coord));
    vec2 weight = fract(coord);
    float top = mix(cloudMaskAt(base, layer), cloudMaskAt(base + ivec2(1, 0), layer), weight.x);
    float bottom = mix(cloudMaskAt(base + ivec2(0, 1), layer), cloudMaskAt(base + ivec2(1, 1), layer), weight.x);
    return mix(top, bottom, weight.y);
}
vec3 cloudBlockCenter(vec3 worldPos, uint faceDirection) {
    vec3 faceNormal = vec3(0.0);
    if (faceDirection == 1u) faceNormal.x = 1.0;
    else if (faceDirection == 2u) faceNormal.x = -1.0;
    else if (faceDirection == 3u) faceNormal.y = 1.0;
    else if (faceDirection == 4u) faceNormal.y = -1.0;
    else if (faceDirection == 5u) faceNormal.z = 1.0;
    else if (faceDirection == 6u) faceNormal.z = -1.0;
    return floor(worldPos + faceNormal * 0.5) + vec3(0.5);
}
float cloudLayerCoverage(vec3 worldPos, uint faceDirection, int layer, float scrollU, float scrollV, float altitude) {
    vec3 blockCenter = cloudBlockCenter(worldPos, faceDirection);
    float verticalDistance = altitude - blockCenter.y;
    if (verticalDistance <= 0.0 || cloudShadowSun.w <= 0.001) return 0.0;
    float sunElevation = max(cloudShadowSun.y, 0.18);
    vec2 projected = blockCenter.xz + worldOrigin.xz + cloudShadowSun.xz * (verticalDistance / sunElevation);
    vec2 uv = projected / 256.0 + vec2(scrollU, scrollV);
    float layerWeight = layer == 0 ? 1.0 : (layer == 1 ? 0.65 : 0.35);
    return cloudMaskSample(uv, layer) * layerWeight;
}
float cloudShadowCoverage(vec3 worldPos, uint faceDirection) {
    float r = cloudLayerCoverage(worldPos, faceDirection, 0, cloudShadowScrollU.x, cloudShadowScrollV.x, cloudShadowAltitudes.x);
    float g = cloudLayerCoverage(worldPos, faceDirection, 1, cloudShadowScrollU.y, cloudShadowScrollV.y, cloudShadowAltitudes.y);
    float b = cloudLayerCoverage(worldPos, faceDirection, 2, cloudShadowScrollU.z, cloudShadowScrollV.z, cloudShadowAltitudes.z);
    return 1.0 - (1.0 - r) * (1.0 - g) * (1.0 - b);
}
float worldLight() {
    if (lightParams.y > 0.5) return 1.0;
    float skyLevel = float(vLightPacked & 0xFu);
    float shadowedSkyLevel = max(0.0, skyLevel - cloudShadowSun.w * cloudShadowCoverage(vWorldPos, vFaceDirection) * 15.0);
    float sky = lightBrightness(shadowedSkyLevel) * lightParams.x;
    float block = lightBrightness(float((vLightPacked >> 4) & 0xFu));
    return max(sky, block);
}
void main() {
    // Discard the mining cell with a tiny epsilon past the boundary (matches the opaque shader):
    // exact bounds let neighbor boundary faces survive and z-fight the shrink cube; 0.002 is
    // invisible (~0.13 px on a 16px tile) but swallows the surviving boundary sliver.
    if (hiddenCell.w > 0.5) {
        if (vWorldPos.x >= hiddenCell.x - 0.002 && vWorldPos.x <= hiddenCell.x + 1.002 &&
            vWorldPos.y >= hiddenCell.y - 0.002 && vWorldPos.y <= hiddenCell.y + 1.002 &&
            vWorldPos.z >= hiddenCell.z - 0.002 && vWorldPos.z <= hiddenCell.z + 1.002) {
            discard;
        }
    }
    vec2 atlasUV = fract(vLocalUV) * vTileRect.zw + vTileRect.xy;
    if (vCustomAtlas != 4u) atlasUV.x = (atlasUV.x + float(vCustomAtlas)) * 0.25;
    vec4 tex = texture(uAtlas, atlasUV);
    vec3 sampledRgb = tex.rgb;
    if (vBiomeHillsGreenTint != 0u && tex.g > tex.r * 1.2 && tex.g > tex.b * 1.2) {
        sampledRgb *= vec3(0.55, 0.76, 0.55);
    }
    if (tex.a < 0.5) discard; // sprite background falls away; no blending
    outColor = vec4(sampledRgb * vColor.rgb * worldLight(), 1.0);
    float dist = length(vWorldPos - cameraPos.xyz);
    float fog = clamp((fogRange.y - dist) / max(fogRange.y - fogRange.x, 1e-5), 0.0, 1.0);
    outColor.rgb = mix(fogColor.rgb, outColor.rgb, fog);
}";
            var cutoutFsSpirv = SpirvCompilation.CompileGlslToSpirv(cutoutFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var cutoutFsDesc = new ShaderDescription(ShaderStages.Fragment, cutoutFsSpirv.SpirvBytes, "main");
            var cutoutShaders = factory.CreateFromSpirv(vsDesc, cutoutFsDesc);
            var cutoutShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { vs, cutoutShaders[1] });
            _cutoutPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = cutoutShaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });

            // Glass frame pass: cutout rules (0.5 alpha discard, no blend) with depth-write ON so
            // the opaque frames occlude things drawn later (water behind glass can't paint over the
            // frame), while the discarded panes leave no depth - water shows through the clear
            // panes. This pass handles BOTH regular glass and the opaque frame pixels of translucent
            // colored glass (whose sentinel vColor.a ~ -200 still discards tex.a < 0.5 normally).
            // BACK culling so inside faces never render through the panes.
            _glassPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = cutoutShaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });

            // Translucent tint pass (colored glass): drawn AFTER water. Only faces with the -200
            // sentinel (translucent) render here, and only their semi-transparent pixels (tex.a <
            // 0.5, which the frame pass discarded) - blended per-pixel with depth-write OFF, so the
            // glass tint paints OVER whatever is behind it (water, terrain) without blocking it.
            // Regular glass faces (sentinel -100) are culled by the shader and never reach here.
            string tintFsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(location=3) in vec3 vWorldPos;
layout(location=5) flat in uint vLightPacked;
layout(location=6) flat in uint vFaceDirection;
layout(location=7) flat in uint vCustomAtlas;
layout(set=1, binding=0) uniform sampler2D uAtlas;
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
layout(location=0) out vec4 outColor;
float lightBrightness(float level) {
    float t = clamp(level / 15.0, 0.0, 1.0);
    return t * t * t * 0.55 + t * 0.45;
}
float cloudMaskAt(ivec2 cell, int layer) {
    int x = (cell.x % 32 + 32) % 32;
    int z = (cell.y % 32 + 32) % 32;
    int row = layer * 32 + z;
    uint rowBits = cloudShadowRows[row / 4][row % 4];
    return float((rowBits >> uint(x)) & 1u);
}
float cloudMaskSample(vec2 uv, int layer) {
    vec2 coord = fract(uv) * 32.0 - 0.5;
    ivec2 base = ivec2(floor(coord));
    vec2 weight = fract(coord);
    float top = mix(cloudMaskAt(base, layer), cloudMaskAt(base + ivec2(1, 0), layer), weight.x);
    float bottom = mix(cloudMaskAt(base + ivec2(0, 1), layer), cloudMaskAt(base + ivec2(1, 1), layer), weight.x);
    return mix(top, bottom, weight.y);
}
vec3 cloudBlockCenter(vec3 worldPos, uint faceDirection) {
    vec3 faceNormal = vec3(0.0);
    if (faceDirection == 1u) faceNormal.x = 1.0;
    else if (faceDirection == 2u) faceNormal.x = -1.0;
    else if (faceDirection == 3u) faceNormal.y = 1.0;
    else if (faceDirection == 4u) faceNormal.y = -1.0;
    else if (faceDirection == 5u) faceNormal.z = 1.0;
    else if (faceDirection == 6u) faceNormal.z = -1.0;
    return floor(worldPos + faceNormal * 0.5) + vec3(0.5);
}
float cloudLayerCoverage(vec3 worldPos, uint faceDirection, int layer, float scrollU, float scrollV, float altitude) {
    vec3 blockCenter = cloudBlockCenter(worldPos, faceDirection);
    float verticalDistance = altitude - blockCenter.y;
    if (verticalDistance <= 0.0 || cloudShadowSun.w <= 0.001) return 0.0;
    float sunElevation = max(cloudShadowSun.y, 0.18);
    vec2 projected = blockCenter.xz + worldOrigin.xz + cloudShadowSun.xz * (verticalDistance / sunElevation);
    vec2 uv = projected / 256.0 + vec2(scrollU, scrollV);
    float layerWeight = layer == 0 ? 1.0 : (layer == 1 ? 0.65 : 0.35);
    return cloudMaskSample(uv, layer) * layerWeight;
}
float cloudShadowCoverage(vec3 worldPos, uint faceDirection) {
    float r = cloudLayerCoverage(worldPos, faceDirection, 0, cloudShadowScrollU.x, cloudShadowScrollV.x, cloudShadowAltitudes.x);
    float g = cloudLayerCoverage(worldPos, faceDirection, 1, cloudShadowScrollU.y, cloudShadowScrollV.y, cloudShadowAltitudes.y);
    float b = cloudLayerCoverage(worldPos, faceDirection, 2, cloudShadowScrollU.z, cloudShadowScrollV.z, cloudShadowAltitudes.z);
    return 1.0 - (1.0 - r) * (1.0 - g) * (1.0 - b);
}
float worldLight() {
    if (lightParams.y > 0.5) return 1.0;
    float skyLevel = float(vLightPacked & 0xFu);
    float shadowedSkyLevel = max(0.0, skyLevel - cloudShadowSun.w * cloudShadowCoverage(vWorldPos, vFaceDirection) * 15.0);
    float sky = lightBrightness(shadowedSkyLevel) * lightParams.x;
    float block = lightBrightness(float((vLightPacked >> 4) & 0xFu));
    return max(sky, block);
}
void main() {
    // Discard the mining cell with a tiny epsilon past the boundary (matches the opaque shader):
    // exact bounds let neighbor boundary faces survive and z-fight the shrink cube; 0.002 is
    // invisible (~0.13 px on a 16px tile) but swallows the surviving boundary sliver.
    if (hiddenCell.w > 0.5) {
        if (vWorldPos.x >= hiddenCell.x - 0.002 && vWorldPos.x <= hiddenCell.x + 1.002 &&
            vWorldPos.y >= hiddenCell.y - 0.002 && vWorldPos.y <= hiddenCell.y + 1.002 &&
            vWorldPos.z >= hiddenCell.z - 0.002 && vWorldPos.z <= hiddenCell.z + 1.002) {
            discard;
        }
    }
    if (vColor.a > -150.0) discard; // only translucent (colored) glass - sentinel ~ -200
    vec2 atlasUV = fract(vLocalUV) * vTileRect.zw + vTileRect.xy;
    atlasUV.x = (atlasUV.x + float(vCustomAtlas)) * 0.25;
    vec4 tex = texture(uAtlas, atlasUV);
    if (tex.a >= 0.5) discard;      // opaque frame pixels already drawn by the glass pass
    outColor = vec4(tex.rgb * vColor.rgb * worldLight(), tex.a);
    float dist = length(vWorldPos - cameraPos.xyz);
    float fog = clamp((fogRange.y - dist) / max(fogRange.y - fogRange.x, 1e-5), 0.0, 1.0);
    outColor.rgb = mix(fogColor.rgb, outColor.rgb, fog);
}";
            var tintFsSpirv = SpirvCompilation.CompileGlslToSpirv(tintFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var tintShaders = factory.CreateFromSpirv(vsDesc, new ShaderDescription(ShaderStages.Fragment, tintFsSpirv.SpirvBytes, "main"));
            var tintShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { vs, tintShaders[1] });
            _translucentPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = tintShaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });

            // Transparent pass (water): blended, depth-write OFF, drawn after opaque + cutout so it
            // tints whatever geometry already rendered instead of depth-blocking it (which made
            // border water walls render as ghosty see-through when their chunk drew before the
            // terrain behind). Culling off matches Cubuild's DoubleSide water material.
            _transparentPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = shaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });

            // Instanced falling-block pipeline: one static cube mesh per block, with per-instance
            // world position + tile rect. Vertex: local cube corner (3) + local UV (2) + shade (4).
            // Instance: worldPos (3) + tileRect (4). Same atlas+fog sets as the world.
            string fallingVsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iWorldPos;
layout(location=4) in vec4 iTileRect;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out vec3 vWorldPos;
layout(location=4) flat out uint vBiomeHillsGreenTint;
layout(location=5) flat out uint vLightPacked;
layout(location=6) flat out uint vFaceDirection;
layout(location=7) flat out uint vCustomAtlas;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    vec3 worldPos = aCorner + iWorldPos;
    vLocalUV = aLocalUV;
    vCustomAtlas = iTileRect.x >= 4.0 ? 4u : (iTileRect.x < 0.0 ? uint(floor(-iTileRect.x)) : 0u);
    vTileRect = iTileRect;
    if (iTileRect.x < 0.0) vTileRect.x = fract(-iTileRect.x);
    else if (vCustomAtlas == 4u) vTileRect.x = iTileRect.x - 4.0;
    vColor = aShade;
    vWorldPos = worldPos;
    vBiomeHillsGreenTint = 0u;
    vLightPacked = 15u; // moving blocks use the shared sky-only day/night scale
    vFaceDirection = 0u;
    gl_Position = projView * vec4(worldPos, 1.0);
}";
            var fallingVsSpirv = SpirvCompilation.CompileGlslToSpirv(fallingVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fallingShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, fallingVsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main")); // reuse world opaque fragment shader

            var fallingVertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aCorner", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aLocalUV", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("aShade", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
            var fallingInstanceLayout = new VertexLayoutDescription(
                new VertexElementDescription("iWorldPos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("iTileRect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
            fallingInstanceLayout.InstanceStepRate = 1;
            var fallingShaderSet = new ShaderSetDescription(new[] { fallingVertexLayout, fallingInstanceLayout }, new[] { fallingShaders[0], fallingShaders[1] });
            _fallingPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = fallingShaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });

            // Item drops: same pipeline idea but with a per-instance quaternion so dropped blocks
            // TUMBLE as they fall. Same vertex layout and resources as the falling pipeline; the
            // instance layout adds iRot and the vertex shader rotates the corner around the cube
            // center (half of ItemDropScale = 0.15 baked here).
            {
                string itemDropVsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iWorldPos;
layout(location=4) in vec4 iTileRect;
layout(location=5) in vec4 iRot;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out vec3 vWorldPos;
layout(location=4) flat out uint vBiomeHillsGreenTint;
layout(location=5) flat out uint vLightPacked;
layout(location=6) flat out uint vFaceDirection;
layout(location=7) flat out uint vCustomAtlas;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    vec3 local = aCorner - vec3(0.15);
    vec3 qv = iRot.xyz;
    vec3 t = 2.0 * cross(qv, local);
    vec3 rotated = local + iRot.w * t + cross(qv, t);
    vec3 worldPos = rotated + iWorldPos;
    vLocalUV = aLocalUV;
    vCustomAtlas = iTileRect.x >= 4.0 ? 4u : (iTileRect.x < 0.0 ? uint(floor(-iTileRect.x)) : 0u);
    vTileRect = iTileRect;
    if (iTileRect.x < 0.0) vTileRect.x = fract(-iTileRect.x);
    else if (vCustomAtlas == 4u) vTileRect.x = iTileRect.x - 4.0;
    vColor = aShade;
    vWorldPos = worldPos;
    vBiomeHillsGreenTint = 0u;
    vLightPacked = 15u;
    vFaceDirection = 0u;
    gl_Position = projView * vec4(worldPos, 1.0);
}";
                var itemDropVsSpirv = SpirvCompilation.CompileGlslToSpirv(itemDropVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
                var itemDropShaders = factory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Vertex, itemDropVsSpirv.SpirvBytes, "main"),
                    new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));
                var itemDropInstanceLayout = new VertexLayoutDescription(
                    new VertexElementDescription("iWorldPos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                    new VertexElementDescription("iTileRect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("iRot", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
                itemDropInstanceLayout.InstanceStepRate = 1;
                var itemDropShaderSet = new ShaderSetDescription(new[] { fallingVertexLayout, itemDropInstanceLayout }, new[] { itemDropShaders[0], itemDropShaders[1] });
                _itemDropPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
                {
                    BlendState = BlendStateDescription.SingleAlphaBlend,
                    DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                    RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                    ShaderSet = itemDropShaderSet,
                    Outputs = _sc.Framebuffer.OutputDescription
                });
            }

            // Genuine-item DROPS: flat camera-facing sprites (like the hotbar icons) instead of
            // tumbling cubes. Same instance data as the cube pass (center + tile rect + rotation;
            // the rotation is ignored). The vertex shader extracts the camera basis from projView
            // and offsets the quad along right/up so it always faces the camera. Half-size baked:
            // 0.175 -> 0.35 world units (a hair larger than the 0.3 drop cube, since a flat sprite
            // reads smaller than a cube).
            {
                string spriteVsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iWorldPos;
layout(location=4) in vec4 iTileRect;
layout(location=5) in vec4 iRot;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out vec3 vWorldPos;
layout(location=4) flat out uint vBiomeHillsGreenTint;
layout(location=5) flat out uint vLightPacked;
layout(location=6) flat out uint vFaceDirection;
layout(location=7) flat out uint vCustomAtlas;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    // projView's top 3x3 rows are the camera basis scaled by the projection factors;
    // normalizing recovers the world-space right/up vectors.
    vec3 right = normalize(vec3(projView[0][0], projView[1][0], projView[2][0]));
    vec3 up    = normalize(vec3(projView[0][1], projView[1][1], projView[2][1]));
    vec3 local = aCorner * 0.175;
    vec3 worldPos = iWorldPos + right * local.x + up * local.y;
    vLocalUV = aLocalUV;
    vTileRect = iTileRect;
    vColor = aShade;
    vWorldPos = worldPos;
    vBiomeHillsGreenTint = 0u;
    vLightPacked = 15u;
    vFaceDirection = 0u;
    vCustomAtlas = iTileRect.x >= 4.0 ? 4u : (iTileRect.x < 0.0 ? uint(floor(-iTileRect.x)) : 0u);
    if (iTileRect.x < 0.0) vTileRect.x = fract(-iTileRect.x);
    else if (vCustomAtlas == 4u) vTileRect.x = iTileRect.x - 4.0;
    gl_Position = projView * vec4(worldPos, 1.0);
}";
                var spriteVsSpirv = SpirvCompilation.CompileGlslToSpirv(spriteVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
                var spriteShaders = factory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Vertex, spriteVsSpirv.SpirvBytes, "main"),
                    // Cutout fragment shader: transparent texels (alpha < 0.5) are DISCARDED so
                    // item art with transparency doesn't leak its black RGB, and writes depth.
                    new ShaderDescription(ShaderStages.Fragment, cutoutFsSpirv.SpirvBytes, "main"));
                var spriteInstanceLayout = new VertexLayoutDescription(
                    new VertexElementDescription("iWorldPos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                    new VertexElementDescription("iTileRect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                    new VertexElementDescription("iRot", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
                spriteInstanceLayout.InstanceStepRate = 1;
                _itemDropSpritePipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
                {
                    BlendState = BlendStateDescription.SingleAlphaBlend,
                    DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                    RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                    ShaderSet = new ShaderSetDescription(new[] { fallingVertexLayout, spriteInstanceLayout }, new[] { spriteShaders[0], spriteShaders[1] }),
                    Outputs = _sc.Framebuffer.OutputDescription
                });
            }

            // Shadow pipeline for item drops - simple horizontal quad with shadow texture
            {
                string shadowVsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iWorldPos;
layout(location=4) in vec4 iTileRect;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    // The quad is flat on the ground (horizontal). Position it slightly below the item.
    vec3 worldPos = iWorldPos + vec3(aCorner.x * 0.15, -0.08, aCorner.y * 0.15);
    vLocalUV = aLocalUV;
    vTileRect = iTileRect;
    vColor = aShade;
    gl_Position = projView * vec4(worldPos, 1.0);
}";

                string shadowFsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
layout(set=1, binding=0) uniform sampler2D uTexture;
layout(set=2, binding=0) uniform FogParams { vec3 fogColor; float fogStart; float fogEnd; float fogDensity; };
layout(location=0) out vec4 outColor;
void main() {
    vec2 uv = vLocalUV * vTileRect.zw + vTileRect.xy;
    vec4 texColor = texture(uTexture, uv);
    outColor = vColor * texColor;
    // Simple fog
    float fogFactor = clamp((vColor.w - 0.5) * 2.0, 0.0, 1.0);
    outColor.rgb = mix(outColor.rgb, fogColor.rgb, fogFactor);
}";

                var shadowVsSpirv = SpirvCompilation.CompileGlslToSpirv(shadowVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
                var shadowFsSpirv = SpirvCompilation.CompileGlslToSpirv(shadowFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
                var shadowShaders = factory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Vertex, shadowVsSpirv.SpirvBytes, "main"),
                    new ShaderDescription(ShaderStages.Fragment, shadowFsSpirv.SpirvBytes, "main"));
                var shadowInstanceLayout = new VertexLayoutDescription(
                    new VertexElementDescription("iWorldPos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                    new VertexElementDescription("iTileRect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
                shadowInstanceLayout.InstanceStepRate = 1;
                _itemDropShadowPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
                {
                    BlendState = BlendStateDescription.SingleAlphaBlend,
                    DepthStencilState = new DepthStencilStateDescription(false, false, ComparisonKind.Always),
                    RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                    ShaderSet = new ShaderSetDescription(new[] { fallingVertexLayout, shadowInstanceLayout }, new[] { shadowShaders[0], shadowShaders[1] }),
                    Outputs = _sc.Framebuffer.OutputDescription
                });
            }

            // Static cube mesh (uploaded once): 24 verts (6 faces x 4) + 36 indices.
            // The FaceVertices table's +Z/-Z entries are wound opposite their normals (the greedy
            // pass corrects them); we must apply the SAME flip here or back-face culling culls
            // the back/front faces and falling blocks render half-invisible.
            var cubeVerts = new float[FallingCubeVerts * (3 + 2 + 4)];
            int cv = 0;
            for (int face = 0; face < 6; face++)
            {
                var src = FallingCubeFaces[face];
                float shade = FallingFaceShade[face];
                const float uvMax = 0.999f;
                // Winding correction on a local copy: if the face's first triangle winds opposite
                // its normal, swap verts 1 and 3 (same as Mesher.EmitBox).
                float[] verts = new float[12];
                Array.Copy(src, verts, 12);
                var p0 = new Point3D(verts[0], verts[1], verts[2]);
                var p1 = new Point3D(verts[3], verts[4], verts[5]);
                var p2 = new Point3D(verts[6], verts[7], verts[8]);
                var e1 = p1 - p0;
                var e2 = p2 - p0;
                var cross = new Point3D(e1.Y * e2.Z - e1.Z * e2.Y, e1.Z * e2.X - e1.X * e2.Z, e1.X * e2.Y - e1.Y * e2.X);
                var n = FallingFaceNormals[face];
                if (cross.X * n.X + cross.Y * n.Y + cross.Z * n.Z < 0)
                {
                    (verts[3], verts[4], verts[5], verts[9], verts[10], verts[11]) =
                        (verts[9], verts[10], verts[11], verts[3], verts[4], verts[5]);
                }
                float[] faceUvs = WorldAlignedCubeFaceUvs(verts, n, uvMax);
                for (int c = 0; c < 4; c++)
                {
                    cubeVerts[cv++] = verts[c * 3 + 0];
                    cubeVerts[cv++] = verts[c * 3 + 1];
                    cubeVerts[cv++] = verts[c * 3 + 2];
                    cubeVerts[cv++] = faceUvs[c * 2 + 0];
                    cubeVerts[cv++] = faceUvs[c * 2 + 1];
                    cubeVerts[cv++] = shade; cubeVerts[cv++] = shade; cubeVerts[cv++] = shade; cubeVerts[cv++] = 1f;
                }
            }
            _fallingVertexBuffer = factory.CreateBuffer(new BufferDescription((uint)cubeVerts.Length * sizeof(float), BufferUsage.VertexBuffer));
            _gd.UpdateBuffer(_fallingVertexBuffer, 0, cubeVerts);
            var cubeIndices = new ushort[FallingCubeIndices];
            int ci = 0;
            for (int face = 0; face < 6; face++)
            {
                int fv = face * 4;
                cubeIndices[ci++] = (ushort)(fv + 0);
                cubeIndices[ci++] = (ushort)(fv + 1);
                cubeIndices[ci++] = (ushort)(fv + 2);
                cubeIndices[ci++] = (ushort)(fv + 0);
                cubeIndices[ci++] = (ushort)(fv + 2);
                cubeIndices[ci++] = (ushort)(fv + 3);
            }
            _fallingIndexBuffer = factory.CreateBuffer(new BufferDescription((uint)cubeIndices.Length * sizeof(ushort), BufferUsage.IndexBuffer));
            _gd.UpdateBuffer(_fallingIndexBuffer, 0, cubeIndices);

            // Scaled-down cube mesh for dropped items (same layout, same pipeline, SAME winding
            // correction as the falling cube - otherwise back-face culling eats some faces).
            {
                var smallVerts = new float[FallingCubeVerts * (3 + 2 + 4)];
                int sv = 0;
                for (int face = 0; face < 6; face++)
                {
                    var src = FallingCubeFaces[face];
                    float shade = FallingFaceShade[face];
                    const float uvMax = 0.999f;
                    float[] verts = new float[12];
                    Array.Copy(src, verts, 12);
                    var p0 = new Point3D(verts[0], verts[1], verts[2]);
                    var p1 = new Point3D(verts[3], verts[4], verts[5]);
                    var p2 = new Point3D(verts[6], verts[7], verts[8]);
                    var e1 = p1 - p0;
                    var e2 = p2 - p0;
                    var cross = new Point3D(e1.Y * e2.Z - e1.Z * e2.Y, e1.Z * e2.X - e1.X * e2.Z, e1.X * e2.Y - e1.Y * e2.X);
                    var n = FallingFaceNormals[face];
                    if (cross.X * n.X + cross.Y * n.Y + cross.Z * n.Z < 0)
                    {
                        (verts[3], verts[4], verts[5], verts[9], verts[10], verts[11]) =
                            (verts[9], verts[10], verts[11], verts[3], verts[4], verts[5]);
                    }
                    float[] faceUvs = WorldAlignedCubeFaceUvs(verts, n, uvMax);
                    for (int c = 0; c < 4; c++)
                    {
                        smallVerts[sv++] = verts[c * 3 + 0] * ItemDropScale;
                        smallVerts[sv++] = verts[c * 3 + 1] * ItemDropScale;
                        smallVerts[sv++] = verts[c * 3 + 2] * ItemDropScale;
                        smallVerts[sv++] = faceUvs[c * 2 + 0];
                        smallVerts[sv++] = faceUvs[c * 2 + 1];
                        smallVerts[sv++] = shade; smallVerts[sv++] = shade; smallVerts[sv++] = shade; smallVerts[sv++] = 1f;
                    }
                }
                _itemDropVertexBuffer = factory.CreateBuffer(new BufferDescription((uint)smallVerts.Length * sizeof(float), BufferUsage.VertexBuffer));
                _gd.UpdateBuffer(_itemDropVertexBuffer, 0, smallVerts);

                // Unit quad (z=0, corners at +/-1) shared by the item-drop sprite and held-sprite
                // pipelines; each shader bakes its own half-size scale. Same 9-float vertex layout
                // as the cubes (aCorner + aLocalUV + aShade), full-bright shade so sprites never
                // pick up cube face shading.
                var quadVerts = new float[4 * (3 + 2 + 4)];
                int qv = 0;
                float[] quadCorners = { -1, -1, 1, -1, 1, 1, -1, 1 };
                float[] quadUvs = { 0, 1, 1, 1, 1, 0, 0, 0 };
                for (int c = 0; c < 4; c++)
                {
                    quadVerts[qv++] = quadCorners[c * 2 + 0];
                    quadVerts[qv++] = quadCorners[c * 2 + 1];
                    quadVerts[qv++] = 0f;
                    quadVerts[qv++] = quadUvs[c * 2 + 0];
                    quadVerts[qv++] = quadUvs[c * 2 + 1];
                    quadVerts[qv++] = 1f; quadVerts[qv++] = 1f; quadVerts[qv++] = 1f; quadVerts[qv++] = 1f;
                }
_spriteVertexBuffer = factory.CreateBuffer(new BufferDescription((uint)quadVerts.Length * sizeof(float), BufferUsage.VertexBuffer));
            _gd.UpdateBuffer(_spriteVertexBuffer, 0, quadVerts);
            var quadIndices = new ushort[] { 0, 1, 2, 0, 2, 3 };
            _spriteIndexBuffer = factory.CreateBuffer(new BufferDescription((uint)quadIndices.Length * sizeof(ushort), BufferUsage.IndexBuffer));
            _gd.UpdateBuffer(_spriteIndexBuffer, 0, quadIndices);

                var smallIndices = new ushort[FallingCubeIndices];
                int si = 0;
                for (int face = 0; face < 6; face++)
                {
                    int fv = face * 4;
                    smallIndices[si++] = (ushort)(fv + 0);
                    smallIndices[si++] = (ushort)(fv + 1);
                    smallIndices[si++] = (ushort)(fv + 2);
                    smallIndices[si++] = (ushort)(fv + 0);
                    smallIndices[si++] = (ushort)(fv + 2);
                    smallIndices[si++] = (ushort)(fv + 3);
                }
_itemDropIndexBuffer = factory.CreateBuffer(new BufferDescription((uint)smallIndices.Length * sizeof(ushort), BufferUsage.IndexBuffer));
                _gd.UpdateBuffer(_itemDropIndexBuffer, 0, smallIndices);
            }

            // Shadow mesh for item drops: a simple horizontal quad (shadow) at y = -0.02
            {
                // Shadow quad: slightly larger than item to cover it, flat on ground
                var shadowVerts = new float[4 * (3 + 2 + 4)];
                int sv = 0;
                float shadowSize = 0.25f; // larger shadow
                float shadowY = -0.02f; // just below item, less z-fighting
                float[] shadowCorners = { -shadowSize, shadowY, -shadowSize,  1f, 0f,  // bottom-left
                                          shadowSize, shadowY, -shadowSize,  1f, 1f,   // bottom-right
                                          shadowSize, shadowY,  shadowSize,  0f, 1f,   // top-right
                                         -shadowSize, shadowY,  shadowSize,  0f, 0f };  // top-left
                float[] shadowUvs = { 0, 1,  1, 1,  1, 0,  0, 0 };
                for (int c = 0; c < 4; c++)
                {
                    shadowVerts[sv++] = shadowCorners[c * 3 + 0];
                    shadowVerts[sv++] = shadowCorners[c * 3 + 1];
                    shadowVerts[sv++] = shadowCorners[c * 3 + 2];
                    shadowVerts[sv++] = shadowUvs[c * 2 + 0];
                    shadowVerts[sv++] = shadowUvs[c * 2 + 1];
                    shadowVerts[sv++] = 1f; shadowVerts[sv++] = 1f; shadowVerts[sv++] = 1f; shadowVerts[sv++] = 1f;
                }
                _shadowVertexBuffer = factory.CreateBuffer(new BufferDescription((uint)shadowVerts.Length * sizeof(float), BufferUsage.VertexBuffer));
                _gd.UpdateBuffer(_shadowVertexBuffer, 0, shadowVerts);
                var shadowIndices = new ushort[] { 0, 1, 2, 0, 2, 3 };
                _shadowIndexBuffer = factory.CreateBuffer(new BufferDescription((uint)shadowIndices.Length * sizeof(ushort), BufferUsage.IndexBuffer));
                _gd.UpdateBuffer(_shadowIndexBuffer, 0, shadowIndices);
            }

            // Create shadow texture (simple radial gradient circle) - darker, larger, stronger
            {
                int texSize = 64; // larger texture for smoother gradient
                byte[] shadowData = new byte[texSize * texSize * 4];
                float center = (texSize - 1) * 0.5f;
                float maxDist = center;
                for (int y = 0; y < texSize; y++)
                {
                    for (int x = 0; x < texSize; x++)
                    {
                        float dx = x - center;
                        float dy = y - center;
                        float dist = (float)Math.Sqrt(dx * dx + dy * dy);
                        float alpha = Math.Max(0f, 1f - dist / maxDist);
                        // Smooth falloff
                        alpha = alpha * alpha;
                        byte a = (byte)(alpha * 200); // max ~80% opacity for visible shadows
                        int i = (y * texSize + x) * 4;
                        shadowData[i + 0] = 0;     // R
                        shadowData[i + 1] = 0;     // G
                        shadowData[i + 2] = 0;     // B
                        shadowData[i + 3] = a;     // A
                    }
                }
                var shadowTexDesc = TextureDescription.Texture2D((uint)64, (uint)64, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled);
                var shadowTexture = _gd.ResourceFactory.CreateTexture(shadowTexDesc);
                _gd.UpdateTexture<byte>(shadowTexture, shadowData, 0, 0, 0, (uint)shadowTexture.Width, (uint)shadowTexture.Height, 1, 0, 0);
                _shadowTextureView = _gd.ResourceFactory.CreateTextureView(shadowTexture);
            }

            // create texture resource set if atlas loaded
            if (_blockAtlasView != null && _atlasSampler != null)
            {
                _textureSet = factory.CreateResourceSet(new ResourceSetDescription(_textureLayout, _blockAtlasView, _atlasSampler, _blockAtlasView, _atlasSampler));
            }

            // Items atlas resource set for item-tile drops (flint, etc).
            if (_itemsAtlasView != null && _atlasSampler != null)
            {
                _itemsTextureSet = factory.CreateResourceSet(new ResourceSetDescription(_textureLayout, _itemsAtlasView, _atlasSampler, _customAtlasView, _atlasSampler));
            }

            // Reuse a single command list across frames instead of allocating one per frame.
            _commandList = factory.CreateCommandList();

            CreateHighlightPipeline();
            CreateChunkBorderPipeline();
            CreateLinkBeamPipeline();
            CreateModelPipeline();
            CreateSkyPipeline();
            CreateCelestialPipelines();
            CreateWorldPlanePipeline(factory);
            CreateCloudPipeline(factory);
            CreateCrosshairPipeline(factory);
            CreateBlitPipeline(factory);
            CreateVignettePipeline(factory);
            CreateBuildGhostPipeline();
        }

        // Fullscreen blit used by resolution scale < 1: samples the offscreen world texture and
        // writes it across the swapchain. A vertex-less triangle (no vertex buffer; gl_VertexIndex
        // positions the corners) keeps this to a single Draw(3) with no per-frame CPU geometry.
        private void CreateBlitPipeline(Veldrid.ResourceFactory factory)
        {
            string blitVsCode = @"#version 450
layout(location=0) out vec2 vUV;
void main() {
    // Triangle corner from vertex index: (0,0) (2,0) (0,2) -> NDC (-1,-1) (3,-1) (-1,3).
    vec2 pos = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
    vUV = vec2(pos.x, 1.0 - pos.y);
    gl_Position = vec4(pos * 2.0 - 1.0, 0.0, 1.0);
}";
            string blitFsCode = @"#version 450
layout(location=0) in vec2 vUV;
layout(set=0, binding=0) uniform sampler2D uScene;
layout(location=0) out vec4 outColor;
void main() {
    outColor = texture(uScene, vUV);
}";
            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(blitVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(blitFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            _blitLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("uScene", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uSceneSampler", ResourceKind.Sampler, ShaderStages.Fragment)));
            // Smooth = linear upscale (blurry); Blocky = nearest (chunky pixels). Both are kept
            // alive and the resource set picks the active one when scale targets are built.
            _blitSamplerLinear = factory.CreateSampler(SamplerDescription.Linear);
            _blitSamplerNearest = factory.CreateSampler(SamplerDescription.Point);

            // No vertex buffer: the shader generates its own triangle, so an EMPTY vertex layout
            // array is required (Veldrid rejects a null/omitted ShaderSet).
            var shaderSet = new ShaderSetDescription(Array.Empty<VertexLayoutDescription>(), new[] { shaders[0], shaders[1] });
            _blitPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, false, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _blitLayout },
                ShaderSet = shaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });
        }

        // Survival-mode vignette: darkens the screen edges via a radial gradient. Drawn as a
        // fullscreen triangle with multiply blending, no textures or uniforms needed.
        private void CreateVignettePipeline(ResourceFactory factory)
        {
string vsCode = @"#version 450
layout(location=0) out vec2 vUV;
void main() {
    vec2 pos = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
    vUV = vec2(pos.x, 1.0 - pos.y);
    gl_Position = vec4(pos * 2.0 - 1.0, 0.0, 1.0);
}";
            string fsCode = @"#version 450
layout(location=0) in vec2 vUV;
layout(location=0) out vec4 outColor;
void main() {
    vec2 d = vUV - 0.5;
    float dist = length(d) * 2.0;
    float vig = pow(dist, 2.5) * 0.15;
    vig = clamp(vig, 0.0, 1.0);
    outColor = vec4(0.0, 0.0, 0.0, vig);
}";
            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var shaderSet = new ShaderSetDescription(Array.Empty<VertexLayoutDescription>(), new[] { shaders[0], shaders[1] });
            _vignettePipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = new BlendStateDescription(RgbaFloat.White, false, new BlendAttachmentDescription(
                    true,
                    BlendFactor.SourceAlpha, BlendFactor.InverseSourceAlpha, BlendFunction.Add,
                    BlendFactor.One, BlendFactor.InverseSourceAlpha, BlendFunction.Add)),
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, false, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = Array.Empty<ResourceLayout>(),
                ShaderSet = shaderSet,
                Outputs = _sc.Framebuffer.OutputDescription
            });
        }

        // GPU-assisted frustum culling compute pipeline. The shader reads a per-chunk struct
        // (AABB min/max + the IndirectDrawIndexedArguments) from a structured buffer, tests all
        // six frustum planes with the positive-vertex trick (same math as ChunkInFrustum), and
        // zeroes InstanceCount for culled chunks. The draw then skips them via
        // DrawIndexedIndirect - no CPU scan, no compaction, no GPU->CPU readback.
        private void CreateCullComputePipeline()
        {
            try
            {
                CreateCullComputePipelineCore();
            }
            catch (Exception ex)
            {
                System.Console.Error.WriteLine($"[GPU-Cull] compute pipeline failed: {ex}");
                _gpuCullSupported = false;
            }

            // HZB support is deliberately independent from ordinary GPU frustum culling. A
            // format, shader, or storage-resource failure leaves the existing culler available.
            if (_gpuCullSupported) InitializeHzbComputePipelines();
        }

        private void CreateCullComputePipelineCore()
        {
            var factory = _gd.ResourceFactory;

            string cullCs = @"#version 450
layout(local_size_x = 64) in;

layout(set=0, binding=0) uniform FrustumPlanes {
    vec4 planes[6];
    uint commandCount;
};

// One entry per chunk command, as a flat uint array (16 uint32s per chunk / 64 bytes).
//   [0..2]   aabbMin xyz (float bits), [3] pad
//   [4..6]   aabbMax xyz (float bits), [7] pad
//   [8..12]  IndirectDrawIndexedArguments (IndexCount, InstanceCount, FirstIndex, VertexOffset, FirstInstance)
//   [13..15] pad
layout(set=1, binding=0) readonly buffer ChunkCullData {
    uint data[];
} chunkData;

layout(set=1, binding=1) buffer IndirectArgs {
    uint args[];
} indirectArgs;

const uint CMD_STRIDE = 5;

void main() {
    uint gi = gl_GlobalInvocationID.x;
    if (gi >= commandCount) return;
    uint base = gi * 16u;
    vec3 minAABB = vec3(uintBitsToFloat(chunkData.data[base + 0]),
                        uintBitsToFloat(chunkData.data[base + 1]),
                        uintBitsToFloat(chunkData.data[base + 2]));
    vec3 maxAABB = vec3(uintBitsToFloat(chunkData.data[base + 4]),
                        uintBitsToFloat(chunkData.data[base + 5]),
                        uintBitsToFloat(chunkData.data[base + 6]));

    bool visible = true;
    for (int p = 0; p < 6 && visible; p++) {
        vec4 pl = planes[p];
        float px = pl.x >= 0.0 ? maxAABB.x : minAABB.x;
        float py = pl.y >= 0.0 ? maxAABB.y : minAABB.y;
        float pz = pl.z >= 0.0 ? maxAABB.z : minAABB.z;
        if (pl.x * px + pl.y * py + pl.z * pz + pl.w < 0.0) {
            visible = false;
        }
    }

    uint outBase = gi * CMD_STRIDE;
    indirectArgs.args[outBase + 0] = chunkData.data[base + 8];                   // IndexCount
    indirectArgs.args[outBase + 1] = visible ? chunkData.data[base + 9] : 0u;    // InstanceCount
    indirectArgs.args[outBase + 2] = chunkData.data[base + 10];                  // FirstIndex
    indirectArgs.args[outBase + 3] = chunkData.data[base + 11];                  // VertexOffset
    indirectArgs.args[outBase + 4] = chunkData.data[base + 12];                  // FirstInstance
}";

            var csSpirv = SpirvCompilation.CompileGlslToSpirv(cullCs, "main", ShaderStages.Compute, GlslCompileOptions.Default);
            var csDesc = new ShaderDescription(ShaderStages.Compute, csSpirv.SpirvBytes, "main");
            var cs = factory.CreateFromSpirv(csDesc);

            _cullDataLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("FrustumPlanes", ResourceKind.UniformBuffer, ShaderStages.Compute)));
            _cullChunkLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("ChunkCullData", ResourceKind.StructuredBufferReadOnly, ShaderStages.Compute),
                new ResourceLayoutElementDescription("IndirectArgs", ResourceKind.StructuredBufferReadWrite, ShaderStages.Compute)));

            _frustumBuffer = factory.CreateBuffer(new BufferDescription(176, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _frustumSet = factory.CreateResourceSet(new ResourceSetDescription(_cullDataLayout, _frustumBuffer));

            // One cull-data buffer (read-only in compute) and one args-output buffer (read-write).
            // Both start empty; sized in EnsureCullCapacity as chunk counts grow. Structured
            // buffers REQUIRE a non-zero StructureByteStride. The shader reads both as flat
            // uint[] arrays, so each buffer's structure stride is sizeof(uint)=4; the compute
            // writes 5 uints per command (20 bytes), which matches IndirectCommandStride when
            // copied into the real indirect buffer for the draw.
            const uint cullDataStride = sizeof(uint);
            const uint cullArgsStride = sizeof(uint);
            _cullDataBuffer = factory.CreateBuffer(new BufferDescription(
                cullDataStride, BufferUsage.StructuredBufferReadOnly, cullDataStride));
            _cullArgsBuffer = factory.CreateBuffer(new BufferDescription(
                cullArgsStride, BufferUsage.StructuredBufferReadWrite, cullArgsStride));
            _cullDataReadSet = factory.CreateResourceSet(new ResourceSetDescription(_cullChunkLayout, _cullDataBuffer, _cullArgsBuffer));
            _cullArgsWriteSet = factory.CreateResourceSet(new ResourceSetDescription(_cullChunkLayout, _cullDataBuffer, _cullArgsBuffer));
            _cullDataCapacityCommands = 0;

            _cullPipeline = factory.CreateComputePipeline(new ComputePipelineDescription(
                cs,
                new[] { _cullDataLayout, _cullChunkLayout },
                64, 1, 1));

            _gpuCullSupported = _gd.Features.ComputeShader && _gd.Features.StructuredBuffer && _gd.Features.DrawIndirect;
            ApplyCullingMode();
        }

        // Resolves the player-chosen culling mode into the effective _gpuCullEnabled flag and
        // invalidates every cached cull-data buffer so the next frame rebuilds them under the
        // new mode. No-op guard: Auto with no compute support stays CPU-side.
        private void ApplyCullingMode()
        {
            if (!_gpuCullSupported)
            {
                _gpuCullEnabled = false;
                return;
            }
            _gpuCullEnabled = _cullMode switch
            {
                CullingMode.Gpu => true,
                CullingMode.Cpu => false,
                // Auto picks whichever path ISSUES THE FEWER DRAW COMMANDS, because that is what
                // dominates once the loaded set gets large:
                //  - D3D11 has no multi-draw indirect. Veldrid emulates DrawIndexedIndirect with one
                //    DrawIndexedInstancedIndirect per command (D3D11CommandList.DrawIndexedIndirectCore
                //    is a plain for-loop), so the GPU path's "submit every command and let culled
                //    chunks cull themselves down to InstanceCount = 0" costs one real driver call per
                //    LOADED chunk per pass - three quarters of the world's ~12.9k chunks at the
                //    former 64-chunk maximum, which is exactly the cost the GPU path exists to avoid.
                //    Compacting on the CPU issues only the chunks actually in view.
                //  - Vulkan/OpenGL have real multi-draw, where submitting everything really is
                //    cheaper than a per-frame CPU scan.
                // Intel keeps the CPU path on every backend - their indirect support is the one that
                // historically misbehaved here.
                _ => !IsIntelGpu(_gd.VendorName) && _gd.BackendType != GraphicsBackend.Direct3D11,
            };
            _gpuCullDataDirty = true;
            _opaqueCullData = Array.Empty<uint>();
            _cutoutCullData = Array.Empty<uint>();
            _glassCullData = Array.Empty<uint>();
            _transparentNonTopCullData = Array.Empty<uint>();
            _transparentTopCullData = Array.Empty<uint>();
        }

        // Settings-menu API: player picks Auto / CPU / GPU.
        public void SetCullingMode(CullingMode mode)
        {
            if (_cullMode == mode) return;
            _cullMode = mode;
            ApplyCullingMode();
        }

        public CullingMode GetCullingMode() => _cullMode;

        // Veldrid reports VendorName like "id:00008086" (hex PCI vendor id) on D3D11, and the GL
        // vendor string ("Intel", "NVIDIA Corporation", ...) on OpenGL. 0x8086 = Intel, 0x10DE =
        // NVIDIA, 0x1002 = AMD. Both formats are checked so Auto still disables GPU culling on
        // Intel hardware even when the game falls back to the OpenGL backend.
        private static bool IsIntelGpu(string vendorName)
        {
            if (string.IsNullOrEmpty(vendorName)) return false;
            int idPos = vendorName.IndexOf("id:", StringComparison.OrdinalIgnoreCase);
            if (idPos >= 0)
            {
                string hex = vendorName.Substring(idPos + 3).Trim();
                if (hex.Length > 8) hex = hex.Substring(hex.Length - 8);
                return uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint id) && id == 0x8086;
            }
            // OpenGL backend: vendor string contains the Intel name.
            return vendorName.Contains("intel", StringComparison.OrdinalIgnoreCase);
        }

        // Pipeline for textured entity models (the duck). Vertices are supplied in world space each
        // frame (transformed on the CPU per instance), so it shares the scene projection/view and
        // samples a dedicated per-entity texture rather than the block atlas.
        private void CreateModelPipeline()
        {
            var factory = _gd.ResourceFactory;

            // Fogged model shaders: players + world mobs fade into the same linear distance fog
            // as terrain (shared FogParams block at set 2, written once per frame by UpdateFog).
            // The VS passes the CPU-transformed world position through for the fog distance.
            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in vec2 aUV;
layout(location=2) in vec4 aColor;
layout(location=0) out vec2 vUV;
layout(location=1) out vec4 vColor;
layout(location=2) out vec3 vWorldPos;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { vUV = aUV; vColor = aColor; vWorldPos = aPosition; gl_Position = projView * vec4(aPosition, 1.0); }";

            string fsCode = @"#version 450
layout(location=0) in vec2 vUV;
layout(location=1) in vec4 vColor;
layout(location=2) in vec3 vWorldPos;
layout(set=1, binding=0) uniform sampler2D uTex;
layout(set=2, binding=0) uniform FogParams {
    vec4 fogColor;   // rgb + pad
    vec2 fogRange;   // start, end
    vec4 cameraPos;  // xyz + pad
    vec4 hiddenCell; // unused here - block keeps the world's uniform layout byte-identical
};
layout(location=0) out vec4 outColor;
void main() {
    vec4 tex = texture(uTex, vUV);
    if (tex.a < 0.5) discard;
    outColor = tex * vColor;
    // Same linear distance fog as terrain: fully fogged at fogRange.y, clear at fogRange.x.
    float dist = length(vWorldPos - cameraPos.xyz);
    float fog = clamp((fogRange.y - dist) / max(fogRange.y - fogRange.x, 1e-5), 0.0, 1.0);
    outColor.rgb = mix(fogColor.rgb, outColor.rgb, fog);
}";

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aUV", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("aColor", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));

            var pipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleOverrideBlend,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                // Cull nothing: the model has thin, single-quad parts (legs/feet) whose winding
                // isn't consistently front-facing, and an opaque duck looks fine drawn double-sided.
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };

            _modelPipeline = factory.CreateGraphicsPipeline(pipelineDesc);

            // First-person hand: same model VERTEX shader (camera-space positions + player skin),
            // but depth testing DISABLED so the hand always renders on top of the world, and set 0
            // is a dedicated camera-space projection (no view transform - the hand is positioned
            // relative to the eye each frame on the CPU). Its fragment shader is a SEPARATE
            // unfogged copy: the hand's positions are camera-space, so feeding them to the world
            // fog block (which measures against the world-space cameraPos) would fog the hand
            // based on nonsense distances. At arm's length it should stay crisp regardless of fog.
            string handVsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in vec2 aUV;
layout(location=2) in vec4 aColor;
layout(location=0) out vec2 vUV;
layout(location=1) out vec4 vColor;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { vUV = aUV; vColor = aColor; gl_Position = projView * vec4(aPosition, 1.0); }";
            string handFsCode = @"#version 450
layout(location=0) in vec2 vUV;
layout(location=1) in vec4 vColor;
layout(set=1, binding=0) uniform sampler2D uTex;
layout(location=0) out vec4 outColor;
void main() {
    vec4 tex = texture(uTex, vUV);
    if (tex.a < 0.5) discard;
    outColor = tex * vColor;
}";
            var handVsSpirv = SpirvCompilation.CompileGlslToSpirv(handVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var handFsSpirv = SpirvCompilation.CompileGlslToSpirv(handFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var handShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, handVsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, handFsSpirv.SpirvBytes, "main"));

            _handPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleOverrideBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { handShaders[0], handShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });

            _handProjBuffer = factory.CreateBuffer(new BufferDescription(64, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _handProjSet = factory.CreateResourceSet(new ResourceSetDescription(_projViewLayout, _handProjBuffer));

            // ---- Held item / block in the fist (camera space, depth OFF) ----------------
            // The selected hotbar stack is drawn in the hand: a textured CUBE for plain blocks
            // and a SLAB for genuine items. Both share one instance layout -
            // iPos(3) + iTileRect(4) + iRot(4) + iScale(1) + iThickness(1) - and the camera-space
            // projection (set 0 = the hand's), so they can never be clipped by terrain or fogged.
            // The cube pass reuses the item-drop cube mesh (0.3 units, per-face shading, 0..1
            // local UVs); the slab pass stacks the item's own sprite through the depth.
            //
            // Why a sprite STACK and not an extruded box: item art is a CUT-OUT - the border of
            // its tile is transparent - so a box's rim faces would sample nothing, get thrown
            // away by the alpha test and the item would still read as a flat decal. Stacking
            // copies of the sprite from the back of the slab to the front sweeps the art's own
            // SILHOUETTE backward: the sliver that peeks out between two copies is the art's
            // edge pixels, so the body follows the shape of the item and looks solid.
            // Perspective spreads the copies apart, and that is what turns the stack into a slab.
string heldBlockVsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iPos;
layout(location=4) in vec4 iTileRect;
layout(location=5) in vec4 iRot;
layout(location=6) in float iScale;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out float vSlice;
layout(location=4) flat out uint vCustomAtlas;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    // The cube mesh spans 0..0.3 - center it on the origin, then apply the held size.
    vec3 local = (aCorner - vec3(0.15)) * iScale;
    vec3 qv = iRot.xyz;
    vec3 t = 2.0 * cross(qv, local);
    vec3 rotated = local + iRot.w * t + cross(qv, t);
    vec3 pos = rotated + iPos;
    vLocalUV = aLocalUV;
    vCustomAtlas = iTileRect.x >= 4.0 ? 4u : (iTileRect.x < 0.0 ? uint(floor(-iTileRect.x)) : 0u);
    vTileRect = iTileRect;
    if (iTileRect.x < 0.0) vTileRect.x = fract(-iTileRect.x);
    else if (vCustomAtlas == 4u) vTileRect.x = iTileRect.x - 4.0;
    vColor = aShade;
    vSlice = 1.0;
    gl_Position = projView * vec4(pos, 1.0);
}";
string heldCardVsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iPos;
layout(location=4) in vec4 iTileRect;
layout(location=5) in vec4 iRot;
layout(location=6) in float iScale;
layout(location=7) in float iThickness;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out float vSlice;
layout(location=4) flat out uint vCustomAtlas;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    // One slice of the slab. The instance index walks the stack from the BACK of the slab
    // (0) to the FRONT (the last one) - and the front slice is drawn last, so with depth
    // testing off it is the one that survives: the item always shows its crisp sprite.
    // iThickness is the slab depth in sprite pixels (1 = one pixel of a 16px sprite); the
    // copies are spread by perspective, so the silhouette sweeps back into a solid body.
    // The stack runs along the item's local -Z: after the hand's tilt that axis points back
    // INTO the screen, so the last slice ends up nearest the camera (and biggest).
    float t = float(gl_InstanceIndex) / SLICES_LAST;
    vec3 local = aCorner * iScale;
    local.z = (1.0 - t * 2.0) * (iThickness * 0.0625) * iScale;
    vec3 qv = iRot.xyz;
    vec3 tq = 2.0 * cross(qv, local);
    vec3 rotated = local + iRot.w * tq + cross(qv, tq);
    vec3 pos = rotated + iPos;
    vLocalUV = aLocalUV;
    vCustomAtlas = iTileRect.x >= 4.0 ? 4u : (iTileRect.x < 0.0 ? uint(floor(-iTileRect.x)) : 0u);
    vTileRect = iTileRect;
    if (iTileRect.x < 0.0) vTileRect.x = fract(-iTileRect.x);
    else if (vCustomAtlas == 4u) vTileRect.x = iTileRect.x - 4.0;
    vColor = aShade;
    vSlice = t;
    gl_Position = projView * vec4(pos, 1.0);
}".Replace("SLICES_LAST", (HeldSlices - 1).ToString());
            // One unfogged cutout fragment shader for both passes: item art is transparent
            // around the shape, block tiles are opaque (the discard never fires for them).
            // vSlice darkens the copies of the stack toward the back, so the sliver of edge
            // pixels that peeks out reads as the shaded side of a solid body.
            // HeldDisco (set 2) carries the Disco Block switch: x = enabled, y = clock seconds,
            // z = phase seed, w = pixelate toggle. When enabled the held surface paints the same
            // animated Disco Block pattern as the world pass instead of sampling the tile.
            string heldFsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(location=3) in float vSlice;
layout(location=4) flat in uint vCustomAtlas;
layout(set=1, binding=0) uniform sampler2D uTex;
layout(set=2, binding=0) uniform HeldDisco { vec4 disco; };
layout(location=0) out vec4 outColor;
float heldDiscoHash(vec3 p) {
    return fract(sin(dot(p, vec3(12.9898, 78.233, 37.719))) * 43758.5453);
}
vec3 heldDiscoHueShift(vec3 color, float angle) {
    const vec3 axis = vec3(0.5773502691896258);
    float c = cos(angle);
    return color * c + cross(axis, color) * sin(angle) + axis * dot(axis, color) * (1.0 - c);
}
vec3 heldDiscoPalette(vec3 base, float hue) {
    vec3 shifted = heldDiscoHueShift(base, hue);
    float luma = dot(shifted, vec3(0.299, 0.587, 0.114));
    return clamp(mix(vec3(luma), shifted, 1.4), 0.0, 1.0);
}
float heldDiscoFractal(vec2 uv, float time) {
    float ang = time * 0.23;
    vec2 c = vec2(0.7885 * cos(ang * 1.3 + 1.1), 0.7885 * sin(ang * 0.9));
    vec2 z = uv;
    float steps = 0.0;
    for (int i = 0; i < 8; i++) {
        z = vec2(z.x * z.x - z.y * z.y, 2.0 * z.x * z.y) + c;
        if (dot(z, z) > 8.0) break;
        steps += 1.0;
    }
    return steps / 8.0;
}
float heldDiscoMetaball(vec2 p, vec2 center, float radius) {
    vec2 d = p - center;
    return (radius * radius) / max(dot(d, d), 0.0008);
}
vec3 heldDiscoColor(float time, vec2 localUv, uint faceDirection, float seed) {
    vec3 faceNormal = vec3(0.0, 0.0, -1.0);
    if (faceDirection == 1u) faceNormal = vec3(1.0, 0.0, 0.0);
    else if (faceDirection == 2u) faceNormal = vec3(-1.0, 0.0, 0.0);
    else if (faceDirection == 3u) faceNormal = vec3(0.0, 1.0, 0.0);
    else if (faceDirection == 4u) faceNormal = vec3(0.0, -1.0, 0.0);
    else if (faceDirection == 5u) faceNormal = vec3(0.0, 0.0, 1.0);
    float t = time + seed * 11.0;
    vec2 faceUv = fract(localUv);
    if (disco.w > 0.5) faceUv = (min(floor(faceUv * 16.0), 15.0) + 0.5) / 16.0;
    vec2 p = faceUv * 2.0 - 1.0;
    float a = t * 0.27;
    float ca = cos(a), sa = sin(a);
    p = mat2(ca, sa, -sa, ca) * p;
    vec2 q = p;
    q += 0.45 * vec2(sin(q.y * 3.1 + t * 1.3 + seed * 5.0), cos(q.x * 2.9 - t * 1.1 + seed));
    q += 0.24 * vec2(sin(q.y * 6.3 - t * 0.9), cos(q.x * 5.7 + t * 1.7));
    float angle = atan(q.y, q.x);
    float swirl = sin(length(q) * 8.0 - t * 2.5 + angle * 3.0 + seed * 6.0);
    float bands = sin(q.x * 9.0 + sin(q.y * 5.0 + t * 1.2) * 2.0 - t * 1.6);
    float plasma = 0.5 + 0.5 * sin(swirl * 2.0 + bands * 1.5 + t * 0.8);
    vec2 c1 = vec2(sin(t * 0.83 + seed * 4.0), cos(t * 0.61)) * 0.62;
    vec2 c2 = vec2(cos(t * 0.57 + 1.7), sin(t * 0.91 + seed * 2.0)) * 0.55;
    vec2 c3 = vec2(sin(t * 0.71 + 3.2), cos(t * 0.77 + seed)) * 0.70;
    vec2 c4 = vec2(cos(t * 1.07 + seed * 1.3), sin(t * 0.65 + 2.4)) * 0.48;
    float m = heldDiscoMetaball(q, c1, 0.42) + heldDiscoMetaball(q, c2, 0.36) + heldDiscoMetaball(q, c3, 0.40) + heldDiscoMetaball(q, c4, 0.32);
    float globs = smoothstep(0.85, 1.9, m);
    float f1 = heldDiscoFractal(q * 1.35 + vec2(t * 0.04, -t * 0.03), t);
    float f2 = heldDiscoFractal(q * 2.1 + vec2(cos(t * 0.21), sin(t * 0.17)), t * 0.8 + 2.0);
    float hue = t * 0.42 + seed * 3.0 + plasma * 1.2 + globs * 0.7 + f1 * 2.5;
    vec3 pal1 = 0.5 + 0.5 * cos(vec3(0.0, 2.1, 4.2) + hue);
    vec3 pal2 = 0.5 + 0.5 * cos(vec3(1.0, 3.3, 5.1) - hue * 0.8 + 1.0);
    vec3 col = mix(pal1, pal2, clamp(q.y * 0.5 + 0.5 + swirl * 0.12, 0.0, 1.0));
    col = heldDiscoPalette(col, hue * 0.8);
    col = mix(col, vec3(1.0, 0.12, 0.85), globs * 0.55);
    col += vec3(0.80, 1.0, 1.0) * pow(f1, 1.5) * 0.55;
    col += vec3(1.0, 0.65, 0.20) * pow(f2, 2.0) * 0.35;
    col *= 0.70 + 0.50 * plasma;
    col *= 0.88 + 0.12 * sin(t * 1.5 + seed * 4.0);
    return clamp(col, 0.0, 1.0);
}
void main() {
    // Disco Block in hand: paint the animated pattern instead of the atlas tile.
    if (disco.x > 0.5) {
        vec3 col = heldDiscoColor(disco.y, vLocalUV, 0u, disco.z);
        outColor = vec4(col, 1.0);
        return;
    }
    vec2 atlasUV = fract(vLocalUV) * vTileRect.zw + vTileRect.xy;
    if (vCustomAtlas != 4u) atlasUV.x = (atlasUV.x + float(vCustomAtlas)) * 0.25;
    vec4 tex = texture(uTex, atlasUV);
    if (tex.a < 0.5) discard;
    outColor = tex * vColor * mix(0.45, 1.0, vSlice);
}";
            var heldBlockVsSpirv = SpirvCompilation.CompileGlslToSpirv(heldBlockVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var heldCardVsSpirv = SpirvCompilation.CompileGlslToSpirv(heldCardVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var heldFsSpirv = SpirvCompilation.CompileGlslToSpirv(heldFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var heldBlockShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, heldBlockVsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, heldFsSpirv.SpirvBytes, "main"));
            var heldCardShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, heldCardVsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, heldFsSpirv.SpirvBytes, "main"));

            var heldVertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aCorner", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aLocalUV", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("aShade", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
            var heldInstanceLayout = new VertexLayoutDescription(
                new VertexElementDescription("iPos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("iTileRect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                new VertexElementDescription("iRot", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4),
                new VertexElementDescription("iScale", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float1),
                new VertexElementDescription("iThickness", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float1));
            heldInstanceLayout.InstanceStepRate = 1;

            _heldBlockPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _heldDiscoLayout },
                ShaderSet = new ShaderSetDescription(new[] { heldVertexLayout, heldInstanceLayout }, new[] { heldBlockShaders[0], heldBlockShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });
            _heldItemPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                // Double-sided: the card is a flat quad and must read from either side.
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _heldDiscoLayout },
                ShaderSet = new ShaderSetDescription(new[] { heldVertexLayout, heldInstanceLayout }, new[] { heldCardShaders[0], heldCardShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });
            // Room for one instance per slice: the GPU fetches instance N at N * stride, so
            // the buffer has to hold a full copy of the data for every slice of the stack.
            _heldInstanceBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(13 * sizeof(float) * HeldSlices), BufferUsage.VertexBuffer | BufferUsage.Dynamic));

            // ---- Held item card (the flat item's sprite, stacked into a slab) -----------
            // The max UV edge is pulled just inside 1.0 so the atlas shader's fract() cannot
            // wrap it onto the tile's first column.
            {
                const float uvMax = 0.999f;
                var cv = new float[4 * (3 + 2 + 4)];
                int p = 0;
                void P(float x, float y, float u, float v)
                {
                    cv[p++] = x; cv[p++] = y; cv[p++] = 0f;
                    cv[p++] = u; cv[p++] = v;
                    cv[p++] = 1f; cv[p++] = 1f; cv[p++] = 1f; cv[p++] = 1f;
                }
                P(-1f, -1f, 0f, uvMax);
                P(1f, -1f, uvMax, uvMax);
                P(1f, 1f, uvMax, 0f);
                P(-1f, 1f, 0f, 0f);

                var ci = new ushort[] { 0, 1, 2, 0, 2, 3 };
                _heldCardVertexBuffer = factory.CreateBuffer(new BufferDescription((uint)cv.Length * sizeof(float), BufferUsage.VertexBuffer));
                _gd.UpdateBuffer(_heldCardVertexBuffer, 0, cv);
                _heldCardIndexBuffer = factory.CreateBuffer(new BufferDescription((uint)ci.Length * sizeof(ushort), BufferUsage.IndexBuffer));
                _gd.UpdateBuffer(_heldCardIndexBuffer, 0, ci);
            }


            // Size from the actual hand mesh (24 verts / 36 indices for the arm cube) - the mesh
            // is built in LoadPlayerResources which runs before this.
            _handVertexBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)Math.Max(_handMesh.Length * sizeof(float), 512), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _handIndexBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)Math.Max(_handIndices.Length * sizeof(ushort), 128), BufferUsage.IndexBuffer));

            if (_duckView != null && _duckSampler != null)
            {
                _duckTextureSet = factory.CreateResourceSet(new ResourceSetDescription(_textureLayout, _duckView, _duckSampler, _customAtlasView, _atlasSampler));
            }

            if (_playerView != null && _playerSampler != null)
            {
                _playerTextureSet = factory.CreateResourceSet(new ResourceSetDescription(_textureLayout, _playerView, _playerSampler, _customAtlasView, _atlasSampler));
            }
        }

        // Textured translucent cube pipeline for Steve's host-authoritative blueprint preview.
        // It depth-tests against the world but never writes depth, so the preview cannot hide
        // terrain, mobs, water, or later ghost cells.
        private void CreateBuildGhostPipeline()
        {
            var factory = _gd.ResourceFactory;
            string vsCode = @"#version 450
layout(location=0) in vec3 aCorner;
layout(location=1) in vec2 aLocalUV;
layout(location=2) in vec4 aShade;
layout(location=3) in vec3 iWorldPos;
layout(location=4) in vec4 iTileRect;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) flat out uint vCustomAtlas;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() {
    vec3 worldPos = aCorner + iWorldPos;
    vLocalUV = aLocalUV;
    vCustomAtlas = iTileRect.x < 0.0 ? uint(floor(-iTileRect.x)) : 0u;
    vTileRect = iTileRect;
    if (iTileRect.x < 0.0) vTileRect.x = fract(-iTileRect.x);
    vColor = aShade;
    gl_Position = projView * vec4(worldPos, 1.0);
}";
            string fsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(location=3) flat in uint vCustomAtlas;
layout(set=1, binding=0) uniform sampler2D uAtlas;
layout(location=0) out vec4 outColor;
void main() {
    vec2 atlasUV = fract(vLocalUV) * vTileRect.zw + vTileRect.xy;
    atlasUV.x = (atlasUV.x + float(vCustomAtlas)) * 0.25;
    vec4 tex = texture(uAtlas, atlasUV);
    if (tex.a < 0.05) discard;
    vec3 base = tex.rgb * vColor.rgb;
    vec3 blueprintTint = vec3(0.22, 0.82, 1.0);
    outColor = vec4(mix(base, blueprintTint, 0.48), tex.a * 0.42);
}";
            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));
            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aCorner", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aLocalUV", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("aShade", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
            var instanceLayout = new VertexLayoutDescription(
                new VertexElementDescription("iWorldPos", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("iTileRect", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
            instanceLayout.InstanceStepRate = 1;
            var shaderSet = new ShaderSetDescription(new[] { vertexLayout, instanceLayout }, new[] { shaders[0], shaders[1] });
            _buildGhostPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout },
                ShaderSet = shaderSet,
                Outputs = _sc.Framebuffer.OutputDescription,
            });
        }

        // Pipeline for the targeted block-face highlight: a translucent quad drawn in world space
        // that shares the scene's projection/view and depth buffer. Depth testing (LessEqual) makes
        // any nearer block occlude it per-pixel, so a partially hidden face is only shown where it
        // is actually visible. Depth writes are disabled so it doesn't perturb subsequent draws.
        private void CreateHighlightPipeline()
        {
            var factory = _gd.ResourceFactory;

            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { gl_Position = projView * vec4(aPosition, 1.0); }";

            string fsCode = @"#version 450
layout(location=0) out vec4 outColor;
void main() { outColor = vec4(1.0, 1.0, 1.0, 0.35); }";

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3));

            var pipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };

            _highlightPipeline = factory.CreateGraphicsPipeline(pipelineDesc);

            _highlightVertexBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(_highlightVertexScratch.Length * sizeof(float)), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _highlightIndexBuffer = factory.CreateBuffer(new BufferDescription(
                6 * sizeof(ushort), BufferUsage.IndexBuffer));
            _gd.UpdateBuffer(_highlightIndexBuffer, 0, new ushort[] { 0, 1, 2, 0, 2, 3 });

            // Shrinking-block mining overlay cube: 24 vertices (packed world format) + 36 indices.
            _shrinkCubeVertexBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(_shrinkCubeVertexScratch.Length * sizeof(float)), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _shrinkCubeIndexBuffer = factory.CreateBuffer(new BufferDescription(
                72 * sizeof(ushort), BufferUsage.IndexBuffer)); // 12 quads (cube + 6 walls)
            var cubeIndices = new ushort[72];
            for (int quad = 0; quad < 12; quad++)
            {
                int fv = quad * 4;
                cubeIndices[quad * 6 + 0] = (ushort)(fv + 0);
                cubeIndices[quad * 6 + 1] = (ushort)(fv + 1);
                cubeIndices[quad * 6 + 2] = (ushort)(fv + 2);
                cubeIndices[quad * 6 + 3] = (ushort)(fv + 0);
                cubeIndices[quad * 6 + 4] = (ushort)(fv + 2);
                cubeIndices[quad * 6 + 5] = (ushort)(fv + 3);
            }
            _gd.UpdateBuffer(_shrinkCubeIndexBuffer, 0, cubeIndices);

            // Dedicated pipeline for the shrinking cube: same packed vertex format + atlas + fog,
            // depth-tested like terrain (so it doesn't paint over blocks behind it), but WITHOUT
            // the hidden-cell discard so the cube itself is visible in the mined cell. Its vertex
            // shader applies a clip-space depth bias (the C++ used glPolygonOffset(-1,-1)) so the
            // cube always wins against coplanar/behind faces - no z-fighting at the cell walls.
            var worldVertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aPack1", VertexElementSemantic.TextureCoordinate, VertexElementFormat.UInt1),
                new VertexElementDescription("aPack2", VertexElementSemantic.TextureCoordinate, VertexElementFormat.UInt1),
                new VertexElementDescription("aPack3", VertexElementSemantic.TextureCoordinate, VertexElementFormat.UInt1),
                new VertexElementDescription("aOrigin", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Int3));
            // Build the shared vertex shader with a configurable clip-space depth bias: the CUBE
            // uses a STRONGER bias so it always wins its faces at the cell boundary; the WALLS use
            // a weaker bias so they show through only where the cube has shrunk away. This is the
            // C++ polygon-offset ordering (walls behind, cube on top).
            string MakeShrinkVs(string biasExpr) => $@"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in uint aPack1;
layout(location=2) in uint aPack2;
layout(location=3) in uint aPack3;
layout(location=4) in ivec3 aOrigin;
layout(location=0) out vec2 vLocalUV;
layout(location=1) out vec4 vTileRect;
layout(location=2) out vec4 vColor;
layout(location=3) out vec3 vWorldPos;
layout(location=7) flat out uint vCustomAtlas;
layout(location=5) flat out uint vLightPacked;
layout(location=6) flat out uint vFaceDirection;
layout(set=0, binding=0) uniform ProjectionView {{ mat4 projView; ivec4 renderOrigin; }};
const float ATLAS_INV_X = 1.0 / 256.0;
const float ATLAS_INV_Y = 1.0 / 256.0;
void main() {{
    float du = float((aPack1 >> 16) & 0xFFFFu) / 256.0;
    float dv = float(aPack1 & 0xFFFFu) / 256.0;
    vLocalUV = vec2(du, dv);
    float tx = float((aPack2 >> 24) & 0xFFu) * ATLAS_INV_X;
    float ty = float((aPack2 >> 16) & 0xFFu) * ATLAS_INV_Y;
    float tw = float((aPack2 >> 8) & 0xFFu) * ATLAS_INV_X;
    float th = float(aPack2 & 0xFFu) * ATLAS_INV_Y;
    vTileRect = vec4(tx, ty, tw, th);
    float shade = float(aPack3 & 0xFFu) / 255.0;
    uint alphaByte = (aPack3 >> 8) & 0xFFu;
    uint mode = (aPack3 >> 16) & 0x3u;
    float alpha = mode == 0u ? float(alphaByte) / 255.0 : (mode == 1u ? -100.0 : -200.0);
    uint skyLight = (aPack3 >> 19) & 0xFu;
    uint blockLight = (aPack3 >> 23) & 0xFu;
    vLightPacked = skyLight | (blockLight << 4);
    vFaceDirection = (aPack3 >> 27) & 0x7u;
    vCustomAtlas = (aPack3 >> 30) & 0x3u;
    vColor = vec4(shade, shade, shade, alpha);
    vec3 relativePos = aPosition + vec3(aOrigin - renderOrigin.xyz);
    vWorldPos = relativePos;
    vec4 clip = projView * vec4(relativePos, 1.0);
    // Polygon-offset equivalent (C++ glPolygonOffset(-1,-1)): pull depth toward the camera.
    clip.z -= {biasExpr} * clip.w;
    gl_Position = clip;
}}";
            string shrinkVsCode = MakeShrinkVs("0.00002");
            string wallVsCode = MakeShrinkVs("0.00001");
            string shrinkFsCode = @"#version 450
layout(location=0) in vec2 vLocalUV;
layout(location=1) in vec4 vTileRect;
layout(location=2) in vec4 vColor;
layout(location=3) in vec3 vWorldPos;
layout(location=5) flat in uint vLightPacked;
layout(location=6) flat in uint vFaceDirection;
layout(location=7) flat in uint vCustomAtlas;
layout(set=1, binding=0) uniform sampler2D uAtlas;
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
layout(location=0) out vec4 outColor;
float lightBrightness(float level) {
    float t = clamp(level / 15.0, 0.0, 1.0);
    return t * t * t * 0.55 + t * 0.45;
}
float cloudMaskAt(ivec2 cell, int layer) {
    int x = (cell.x % 32 + 32) % 32;
    int z = (cell.y % 32 + 32) % 32;
    int row = layer * 32 + z;
    uint rowBits = cloudShadowRows[row / 4][row % 4];
    return float((rowBits >> uint(x)) & 1u);
}
float cloudMaskSample(vec2 uv, int layer) {
    vec2 coord = fract(uv) * 32.0 - 0.5;
    ivec2 base = ivec2(floor(coord));
    vec2 weight = fract(coord);
    float top = mix(cloudMaskAt(base, layer), cloudMaskAt(base + ivec2(1, 0), layer), weight.x);
    float bottom = mix(cloudMaskAt(base + ivec2(0, 1), layer), cloudMaskAt(base + ivec2(1, 1), layer), weight.x);
    return mix(top, bottom, weight.y);
}
vec3 cloudBlockCenter(vec3 worldPos, uint faceDirection) {
    vec3 faceNormal = vec3(0.0);
    if (faceDirection == 1u) faceNormal.x = 1.0;
    else if (faceDirection == 2u) faceNormal.x = -1.0;
    else if (faceDirection == 3u) faceNormal.y = 1.0;
    else if (faceDirection == 4u) faceNormal.y = -1.0;
    else if (faceDirection == 5u) faceNormal.z = 1.0;
    else if (faceDirection == 6u) faceNormal.z = -1.0;
    return floor(worldPos + faceNormal * 0.5) + vec3(0.5);
}
float cloudLayerCoverage(vec3 worldPos, uint faceDirection, int layer, float scrollU, float scrollV, float altitude) {
    vec3 blockCenter = cloudBlockCenter(worldPos, faceDirection);
    float verticalDistance = altitude - blockCenter.y;
    if (verticalDistance <= 0.0 || cloudShadowSun.w <= 0.001) return 0.0;
    float sunElevation = max(cloudShadowSun.y, 0.18);
    vec2 projected = blockCenter.xz + worldOrigin.xz + cloudShadowSun.xz * (verticalDistance / sunElevation);
    vec2 uv = projected / 256.0 + vec2(scrollU, scrollV);
    float layerWeight = layer == 0 ? 1.0 : (layer == 1 ? 0.65 : 0.35);
    return cloudMaskSample(uv, layer) * layerWeight;
}
float cloudShadowCoverage(vec3 worldPos, uint faceDirection) {
    float r = cloudLayerCoverage(worldPos, faceDirection, 0, cloudShadowScrollU.x, cloudShadowScrollV.x, cloudShadowAltitudes.x);
    float g = cloudLayerCoverage(worldPos, faceDirection, 1, cloudShadowScrollU.y, cloudShadowScrollV.y, cloudShadowAltitudes.y);
    float b = cloudLayerCoverage(worldPos, faceDirection, 2, cloudShadowScrollU.z, cloudShadowScrollV.z, cloudShadowAltitudes.z);
    return 1.0 - (1.0 - r) * (1.0 - g) * (1.0 - b);
}
float worldLight() {
    if (lightParams.y > 0.5) return 1.0;
    float skyLevel = float(vLightPacked & 0xFu);
    float shadowedSkyLevel = max(0.0, skyLevel - cloudShadowSun.w * cloudShadowCoverage(vWorldPos, vFaceDirection) * 15.0);
    float sky = lightBrightness(shadowedSkyLevel) * lightParams.x;
    float block = lightBrightness(float((vLightPacked >> 4) & 0xFu));
    return max(sky, block);
}
void main() {
    // No hidden-cell discard here - the shrink cube must draw inside the mined cell.
    vec2 atlasUV = fract(vLocalUV) * vTileRect.zw + vTileRect.xy;
    atlasUV.x = (atlasUV.x + float(vCustomAtlas)) * 0.25;
    vec4 tex = texture(uAtlas, atlasUV);
    outColor = vec4(tex.rgb * vColor.rgb * worldLight(), 1.0);
    float dist = length(vWorldPos - cameraPos.xyz);
    float fog = clamp((fogRange.y - dist) / max(fogRange.y - fogRange.x, 1e-5), 0.0, 1.0);
    outColor.rgb = mix(fogColor.rgb, outColor.rgb, fog);
}";
            var shrinkVsSpirv = SpirvCompilation.CompileGlslToSpirv(shrinkVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var shrinkFsSpirv = SpirvCompilation.CompileGlslToSpirv(shrinkFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shrinkShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, shrinkVsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, shrinkFsSpirv.SpirvBytes, "main"));
            var wallVsSpirv = SpirvCompilation.CompileGlslToSpirv(wallVsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var wallShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, wallVsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, shrinkFsSpirv.SpirvBytes, "main"));
            _shrinkCubePipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                // Culling OFF, matching the C++ breaking cube (it never enables GL_CULL_FACE).
                // The shrink cube's winding is camera-independent - back-face culling would kill
                // the faces whose winding reads clockwise from the viewer (e.g. north/south).
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = new ShaderSetDescription(new[] { worldVertexLayout }, new[] { shrinkShaders[0], shrinkShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });

            // Neighbor-wall pipeline: same fragment shader but a WEAKER vertex depth bias than the
            // cube. Faithful to C++ BreakingBlockRenderer::render, which renders adjacent faces
            // FIRST then the shrinking block LAST (both glPolygonOffset(-1,-1)): the walls (drawn
            // first, weaker bias) show through only where the cube has shrunk away, and the cube
            // (drawn after, stronger bias) wins everywhere it still covers. Walls write depth,
            // like the C++ (no glDepthMask(false) during the breaking render).
            _shrinkWallPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _textureLayout, _fogLayout },
                ShaderSet = new ShaderSetDescription(new[] { worldVertexLayout }, new[] { wallShaders[0], wallShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });
        }

        // Pipeline for chunk border wireframe rendering (F3 debug)
        private void CreateChunkBorderPipeline()
        {
            var factory = _gd.ResourceFactory;

            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { gl_Position = projView * vec4(aPosition, 1.0); }";

            string fsCode = @"#version 450
layout(location=0) out vec4 outColor;
void main() { outColor = vec4(0.0, 1.0, 0.0, 0.5); }"; // Green wireframe

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3));

            var pipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.LineList,
                ResourceLayouts = new[] { _projViewLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };

            _chunkBorderPipeline = factory.CreateGraphicsPipeline(pipelineDesc);

            _chunkBorderVertexBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(_chunkBorderVertexScratch.Length * sizeof(float)), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _chunkBorderIndexBuffer = factory.CreateBuffer(new BufferDescription(
                256 * sizeof(ushort), BufferUsage.IndexBuffer | BufferUsage.Dynamic));
        }

        // Solid coupling beams between linked carts. Bare world-space position in, a flat brown
        // fragment out; TriangleList so each beam is a thin oriented box. Depth-tested (so terrain
        // occludes it) but depth-write off, and culling off so the box reads solid from any angle.
        private void CreateLinkBeamPipeline()
        {
            var factory = _gd.ResourceFactory;

            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { gl_Position = projView * vec4(aPosition, 1.0); }";

            string fsCode = @"#version 450
layout(location=0) out vec4 outColor;
void main() { outColor = vec4(0.36, 0.24, 0.12, 1.0); }"; // dark wood / rope brown

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3));

            var pipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };

            _linkBeamPipeline = factory.CreateGraphicsPipeline(pipelineDesc);
            _linkBeamVertexBuffer = factory.CreateBuffer(new BufferDescription(
                (uint)(_linkBeamVertexScratch.Length * sizeof(float)), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
        }

        // Full-screen sky background: clip-space positions cover the viewport while the color
        // attribute carries an affine world-space ray that the fragment shader normalizes. Drawn
        // with depth-write OFF before the world so terrain always paints over it.
        private void CreateSkyPipeline()
        {
            var factory = _gd.ResourceFactory;

            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in vec4 aColor;
layout(location=0) out vec3 vRayDirection;
void main() {
    vRayDirection = aColor.xyz;
    gl_Position = vec4(aPosition.xy, 0.0, 1.0);
}";

            string fsCode = @"#version 450
layout(location=0) in vec3 vRayDirection;
layout(set=0, binding=0) uniform SkyFog {
    vec4 fogColor;     // horizon/fog color (matches world fog so terrain fades in seamlessly)
    vec2 weatherFog;   // x = visual weather haze strength, y unused
    vec4 sunDirectionTwilight; // xyz = sun direction, w = golden-hour intensity
    vec4 skyTop;       // overhead sky color
    vec4 skyBottom;    // below-horizon color
    vec4 aurora;       // xyz = base aurora color, w = intensity
    vec4 auroraTime;   // xyz = drifting phase, w unused
};
layout(location=0) out vec4 outColor;
float auroraHash(vec2 p) {
    return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453123);
}
float auroraNoise(vec2 p) {
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(auroraHash(i), auroraHash(i + vec2(1.0, 0.0)), u.x),
               mix(auroraHash(i + vec2(0.0, 1.0)), auroraHash(i + vec2(1.0, 1.0)), u.x), u.y);
}
float auroraFbm(vec2 p) {
    float v = 0.0;
    float a = 0.5;
    for (int i = 0; i < 4; i++) {
        v += a * auroraNoise(p);
        p = p * 2.03 + vec2(19.7, 7.3);
        a *= 0.5;
    }
    return v;
}
void main() {
    // The vertex ray vectors are intentionally unnormalized: affine interpolation across either
    // triangle reconstructs the same ray at a given clip-space coordinate, avoiding a diagonal
    // interpolation seam. Normalize once here to get the world-space view direction.
    vec3 viewDir = normalize(vRayDirection);
    // Preserve the existing sky palette and gradient width: fog color at the horizon, bright
    // overhead, and the darkened undersky below. Both ramps meet continuously at the horizon.
    float up = clamp(viewDir.y * 0.55, -1.0, 1.0);
    vec3 col;
    if (up >= 0.0) {
        col = mix(fogColor.rgb, skyTop.rgb, smoothstep(0.0, 1.0, up));
    } else {
        // Keep smoothstep edges ascending; reversed edges are undefined in GLSL. This ramp reaches
        // fogColor at 0.
        float underBlend = smoothstep(-1.0, 0.0, up);
        col = mix(skyBottom.rgb, fogColor.rgb, underBlend);
    }

    // Aurora borealis: three irregular curtains ringing the whole azimuth. Large-scale FBM
    // fields sampled through the azimuth circle (seamless, and always in the atan() range)
    // warp each band's height, ragged edge, width and active segments; the fields drift in
    // opposing directions over time so the shapes churn instead of repeating a sine pattern.
    // Each band has a sharp lower border with a diffuse top, noise-bent rays, a slow pulsing
    // gain, and a green-to-violet colour gradient that pinks up in the most active patches.
    vec3 auroraCol = vec3(0.0);
    if (aurora.w > 0.0) {
        float elevation = viewDir.y;
        float azim = atan(viewDir.x, viewDir.z);
        // Pixelate to match the voxel style: snap the direction inputs to a coarse angular
        // grid so every term below (noise fields, band profile, rays, gradient) is constant
        // per cell and the curtains render as chunky blocks instead of smooth gradients.
        // Snapping in world direction (not screen space) keeps the cells stable as the
        // camera moves, like a texture painted on the sky dome.
        float pixelStep = 0.012;
        elevation = floor(elevation / pixelStep + 0.5) * pixelStep;
        azim = floor((azim + 3.14159265) / pixelStep + 0.5) * pixelStep - 3.14159265;
        float t = auroraTime.x;
        float horizonFade = smoothstep(0.02, 0.18, elevation);
        vec2 circ = vec2(cos(azim), sin(azim));
        float warp = auroraFbm(circ * 1.7 + vec2(t * 0.055, -t * 0.038));
        float activ = auroraFbm(circ * 3.1 + vec2(-t * 0.041, t * 0.062) + 7.3);
        float fine = auroraFbm(circ * 7.0 + vec2(t * 0.09, t * 0.05) + 3.1);
        vec3 col = vec3(0.0);
        for (int b = 0; b < 3; b++) {
            float fb = float(b);
            float bandCenter = 0.32 + fb * 0.14
                + (warp - 0.47) * 0.34
                + (fine - 0.47) * 0.12
                + 0.04 * sin(azim * 3.0 - t * (0.35 + fb * 0.16) + fb * 2.4);
            float de = elevation - bandCenter + (activ - 0.47) * 0.08;
            float width = (0.16 - fb * 0.02) * (0.65 + 0.8 * activ);
            float sigma = de < 0.0 ? width * 0.55 : width * 1.25;
            float profile = exp(-(de / sigma) * (de / sigma));
            float rays = 0.60 + 0.40 * sin(azim * 26.0 + warp * 9.0 + fine * 5.0 - t * (1.2 + fb * 0.5) + fb * 1.9);
            rays *= 0.55 + 0.75 * fine;
            float gain = 0.45 + 0.55 * (0.5 + 0.5 * sin(t * (0.10 + fb * 0.045) + fb * 2.4));
            float activity = 0.22 + 1.25 * activ;
            float grad = clamp(de * 2.5 + 0.5, 0.0, 1.0);
            vec3 ribbonColor = mix(vec3(0.15, 1.0, 0.45), vec3(0.10, 0.90, 0.75), smoothstep(0.0, 0.55, grad));
            ribbonColor = mix(ribbonColor, vec3(0.55, 0.25, 0.95), smoothstep(0.55, 1.0, grad));
            ribbonColor = mix(ribbonColor, vec3(0.90, 0.30, 0.70), smoothstep(0.55, 0.9, activ) * 0.35 * smoothstep(0.4, 1.0, grad));
            float ed = (de + width * 0.35) / (width * 0.20);
            ribbonColor += vec3(0.35, 0.10, 0.45) * exp(-ed * ed) * 0.6;
            col += ribbonColor * profile * rays * gain * activity * aurora.w * horizonFade * 0.70;
        }
        auroraCol = col;
        // Ambient green haze: a broad diffuse wash centred on the middle curtain, brightened
        // by the same activity field so it glows most where the aurora is active while still
        // filling the gaps between ribbons like the original aurora pass did. Uses the
        // snapped inputs above, so it stays pixelated with the curtains, and its peak is
        // kept well below the curtain cores so it complements rather than covers them.
        float hazeCenter = 0.46 + (warp - 0.47) * 0.34 + (fine - 0.47) * 0.12;
        float hd = elevation - hazeCenter;
        float haze = exp(-(hd / 0.55) * (hd / 0.55));
        auroraCol += vec3(0.08, 0.42, 0.20) * haze * (0.55 + 0.45 * activ) * aurora.w * horizonFade * 0.45;
    }
    col = col + auroraCol;

    // Keep the base sky gradient unchanged. At twilight, tint only a tight angular area around
    // the actual sun direction with a Minecraft-like amber/orange scattering glow.
    float twilight = clamp(sunDirectionTwilight.w, 0.0, 1.0);
    vec3 sunDir = normalize(sunDirectionTwilight.xyz);
    float sunAlignment = max(dot(viewDir, sunDir), 0.0);
    float lowSunFade = 1.0 - smoothstep(0.35, 0.82, abs(sunDir.y));
    // Keep the horizon itself warm while the sun is setting, then fade the glow out just after
    // the sun crosses above the horizon.
    float belowHorizonFade = 1.0 - smoothstep(0.0, 0.006, sunDir.y);
    float halo = (pow(sunAlignment, 4.0) * 0.24
        + pow(sunAlignment, 12.0) * 0.38
        + pow(sunAlignment, 32.0) * 0.42)
        * lowSunFade * twilight * belowHorizonFade;
    col = mix(col, vec3(1.0, 0.55, 0.25), clamp(halo, 0.0, 0.72));
    // Full fog strength completely veils the sky and the localized sun glow. During the fade,
    // the sky washes smoothly toward its horizon haze color.
    float hazeAmount = clamp(weatherFog.x, 0.0, 1.0);
    col = mix(col, fogColor.rgb, hazeAmount);
    outColor = vec4(col, 1.0);
}";

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aColor", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));

            // Dedicated sky uniform; preserve the existing 80-byte std140 layout:
            // fogColor(16) + weatherFog(8, padded to 16) + sunDirectionTwilight(16) +
            // skyTop(16) + skyBottom(16).
            _skyFogLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("SkyFog", ResourceKind.UniformBuffer, ShaderStages.Fragment)));
            _skyFogBuffer = factory.CreateBuffer(new BufferDescription(112, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _skyFogSet = factory.CreateResourceSet(new ResourceSetDescription(_skyFogLayout, _skyFogBuffer));

            // The sky matrix is still used by the celestial passes for their rotation-only view * projection.
            _skyMatrixBuffer = factory.CreateBuffer(new BufferDescription(64, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _skyMatrixSet = factory.CreateResourceSet(new ResourceSetDescription(_projViewLayout, _skyMatrixBuffer));

            var pipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _skyFogLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };

            _skyPipeline = factory.CreateGraphicsPipeline(pipelineDesc);

            // One full-screen quad: 4 vertices of clip position(3)+world ray(4) = 28 floats.
            _skyVertexBuffer = factory.CreateBuffer(new BufferDescription(
                4 * 7 * sizeof(float), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _skyIndexBuffer = factory.CreateBuffer(new BufferDescription(
                6 * sizeof(ushort), BufferUsage.IndexBuffer));
            _gd.UpdateBuffer(_skyIndexBuffer, 0, new ushort[] { 0, 1, 2, 0, 2, 3 });
        }

        // Sun, moon and stars. Sun/moon are textured quads drawn
        // with ADDITIVE blending into the sky's rotation (rotate by celestialAngle around X); stars
        // are a precompiled field of small quads with alpha = getStarBrightness.
        private void CreateCelestialPipelines()
        {
            var factory = _gd.ResourceFactory;

            // Sun/moon: pos(3) + uv(2) + opacity, texture from set 1, depth off (drawn on sky).
            string celestialVs = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in vec2 aUV;
layout(location=2) in float aOpacity;
layout(location=0) out vec2 vUV;
layout(location=1) out float vOpacity;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { vUV = aUV; vOpacity = aOpacity; gl_Position = projView * vec4(aPosition, 1.0); }";
            string celestialFs = @"#version 450
layout(location=0) in vec2 vUV;
layout(location=1) in float vOpacity;
layout(set=1, binding=0) uniform sampler2D uTex;
layout(location=0) out vec4 outColor;
void main() { vec4 tex = texture(uTex, vUV); outColor = vec4(tex.rgb, tex.a * vOpacity); }";
            var cvSpirv = SpirvCompilation.CompileGlslToSpirv(celestialVs, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var cfSpirv = SpirvCompilation.CompileGlslToSpirv(celestialFs, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var celestialShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, cvSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, cfSpirv.SpirvBytes, "main"));
            var celestialLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aUV", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2),
                new VertexElementDescription("aOpacity", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float1));
            _celestialTextureLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("uTex", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uTexSampler", ResourceKind.Sampler, ShaderStages.Fragment)));
            var celestialPipelineDesc = new GraphicsPipelineDescription()
            {
                // Alpha-blend the 16x16 sun/moon sprites over the sky (additive
                // GL_ONE/GL_ONE; the texture has its own alpha so SingleAlphaBlend reads the same).
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _celestialTextureLayout },
                ShaderSet = new ShaderSetDescription(new[] { celestialLayout }, new[] { celestialShaders[0], celestialShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };
            _celestialPipeline = factory.CreateGraphicsPipeline(celestialPipelineDesc);
            _celestialVertexBuffer = factory.CreateBuffer(new BufferDescription(
                8 * 6 * sizeof(float), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _celestialIndexBuffer = factory.CreateBuffer(new BufferDescription(
                12 * sizeof(ushort), BufferUsage.IndexBuffer));
            _gd.UpdateBuffer(_celestialIndexBuffer, 0, new ushort[] { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 });

            // Load the 16x16 sun/moon textures.
            try
            {
                byte[]? sunBytes = LoadImageBytes("sun.png");
                byte[]? moonBytes = LoadImageBytes("moon.png");
                if (sunBytes != null)
                {
                    var img = StbImageSharp.ImageResult.FromMemory(sunBytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                    var tex = _gd.ResourceFactory.CreateTexture(TextureDescription.Texture2D((uint)img.Width, (uint)img.Height, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
                    _gd.UpdateTexture(tex, img.Data, 0, 0, 0, (uint)img.Width, (uint)img.Height, 1, 0, 0);
                    _sunTexture = tex;
                    _sunView = _gd.ResourceFactory.CreateTextureView(tex);
                }
                if (moonBytes != null)
                {
                    var img = StbImageSharp.ImageResult.FromMemory(moonBytes, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
                    var tex = _gd.ResourceFactory.CreateTexture(TextureDescription.Texture2D((uint)img.Width, (uint)img.Height, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
                    _gd.UpdateTexture(tex, img.Data, 0, 0, 0, (uint)img.Width, (uint)img.Height, 1, 0, 0);
                    _moonTexture = tex;
                    _moonView = _gd.ResourceFactory.CreateTextureView(tex);
                }
                _celestialSampler = _gd.ResourceFactory.CreateSampler(new SamplerDescription(
                    SamplerAddressMode.Clamp, SamplerAddressMode.Clamp, SamplerAddressMode.Clamp,
                    SamplerFilter.MinPoint_MagPoint_MipPoint, null, 1, 0, 0, 0, SamplerBorderColor.TransparentBlack));
                if (_sunView != null && _celestialSampler != null)
                    _sunTextureSet = factory.CreateResourceSet(new ResourceSetDescription(_celestialTextureLayout, _sunView, _celestialSampler));
                if (_moonView != null && _celestialSampler != null)
                    _moonTextureSet = factory.CreateResourceSet(new ResourceSetDescription(_celestialTextureLayout, _moonView, _celestialSampler));
            }
            catch { }

            // Stars: pos(3) + color(4) quads, white with alpha, drawn with additive blend.
            string starVs = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in vec4 aColor;
layout(location=0) out vec4 vColor;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { vColor = aColor; gl_Position = projView * vec4(aPosition, 1.0); }";
            string starFs = @"#version 450
layout(location=0) in vec4 vColor;
layout(location=0) out vec4 outColor;
void main() { outColor = vColor; }";
            var svSpirv = SpirvCompilation.CompileGlslToSpirv(starVs, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var sfSpirv = SpirvCompilation.CompileGlslToSpirv(starFs, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var starShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, svSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, sfSpirv.SpirvBytes, "main"));
            var starLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aColor", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float4));
            var starPipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout },
                ShaderSet = new ShaderSetDescription(new[] { starLayout }, new[] { starShaders[0], starShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };
            _starPipeline = factory.CreateGraphicsPipeline(starPipelineDesc);

            // Galaxies: same pos(3)+color(4) quad format as stars, but ADDITIVE blend
            // (GL_SRC_ALPHA, GL_ONE) so overlapping galaxy particles glow like the C++ build.
            var galaxyPipelineDesc = new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAdditiveBlend,
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout },
                ShaderSet = new ShaderSetDescription(new[] { starLayout }, new[] { starShaders[0], starShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            };
            _galaxyPipeline = factory.CreateGraphicsPipeline(galaxyPipelineDesc);
        }


        // The "world from above" plane: a giant flat green+water textured quad at WorldPlaneY,
        // shown only when the player is very high. Uses the wide-far matrix so it stretches past
        // terrain; depth disabled + drawn BEFORE the world so real terrain paints over it.
        private void CreateWorldPlanePipeline(ResourceFactory factory)
        {
            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in vec2 aUV;
layout(location=0) out vec2 vUV;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; };
void main() { vUV = aUV; gl_Position = projView * vec4(aPosition, 1.0); }";
            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);

            string fsCode = @"#version 450
layout(location=0) in vec2 vUV;
layout(set=1, binding=0) uniform sampler2D uEarth;
layout(location=0) out vec4 outColor;
void main() {
    vec4 tex = texture(uEarth, vUV);
    outColor = vec4(tex.rgb, 1.0);
}";

            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aUV", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2));

            _worldPlaneLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("uEarth", ResourceKind.TextureReadOnly, ShaderStages.Fragment),
                new ResourceLayoutElementDescription("uEarthSampler", ResourceKind.Sampler, ShaderStages.Fragment)));
            _worldPlaneTexture = factory.CreateTexture(TextureDescription.Texture2D(
                256, 256, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
            _worldPlaneTextureView = factory.CreateTextureView(_worldPlaneTexture);
            _gd.UpdateTexture(_worldPlaneTexture, GenerateWorldPlaneTexture(_cloudSeed), 0, 0, 0, 256, 256, 1, 0, 0);
            _worldPlaneTextureSet = factory.CreateResourceSet(new ResourceSetDescription(_worldPlaneLayout, _worldPlaneTextureView,
                factory.CreateSampler(new SamplerDescription(
                    SamplerAddressMode.Wrap,
                    SamplerAddressMode.Wrap,
                    SamplerAddressMode.Wrap,
                    SamplerFilter.MinLinear_MagLinear_MipLinear,
                    null,
                    1,
                    0,
                    uint.MaxValue,
                    0,
                    SamplerBorderColor.TransparentBlack))));
            // The wide-far matrix lives with the world plane (its only consumer): created HERE,
            // before the resource set that references it.
            // Cloud vertices subtract the same integer render origin as terrain, so this buffer
            // must include both the matrix and the trailing ivec4 origin from ProjectionView.
            _cloudMatrixBuffer = factory.CreateBuffer(new BufferDescription(80, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
            _cloudMatrixSet = factory.CreateResourceSet(new ResourceSetDescription(_projViewLayout, _cloudMatrixBuffer));
            _worldPlaneMatrixSet = factory.CreateResourceSet(new ResourceSetDescription(_projViewLayout, _cloudMatrixBuffer));

            _worldPlanePipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleDisabled,
                // Drawn BEFORE the world with depth disabled: it only shows where terrain isn't.
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _worldPlaneLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });

            _worldPlaneVertexBuffer = factory.CreateBuffer(new BufferDescription(
                4 * 5 * sizeof(float), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _worldPlaneIndexBuffer = factory.CreateBuffer(new BufferDescription(
                6 * sizeof(ushort), BufferUsage.IndexBuffer));
            _gd.UpdateBuffer(_worldPlaneIndexBuffer, 0, new ushort[] { 0, 1, 2, 0, 2, 3 });
        }

        // Repeated voxel-puff tile. Geometry is static between world-seed changes; a compact
        // per-instance offset buffer recenters the tile copies and scrolls the cloud field.
        private void CreateCloudPipeline(ResourceFactory factory)
        {
            string vsCode = @"#version 450
layout(location=0) in vec3 aPosition;
layout(location=1) in float aShade;
layout(location=2) in vec2 iOffset;
layout(location=0) out vec3 vWorldPosition;
layout(location=1) out float vShade;
layout(set=0, binding=0) uniform ProjectionView { mat4 projView; ivec4 renderOrigin; };
void main() {
    vec3 worldPosition = aPosition + vec3(iOffset.x, 0.0, iOffset.y);
    worldPosition.y -= float(renderOrigin.y);
    vWorldPosition = worldPosition;
    vShade = aShade;
    gl_Position = projView * vec4(worldPosition, 1.0);
}";

            string fsCode = @"#version 450
layout(location=0) in vec3 vWorldPosition;
layout(location=1) in float vShade;
layout(set=1, binding=0) uniform CloudParams {
    vec4 centerOpacityExtent; // camera X/Z, opacity, radial extent
    vec4 fadeParams;          // fade width, unused
};
layout(location=0) out vec4 outColor;
void main() {
    float distanceFromCenter = length(vWorldPosition.xz - centerOpacityExtent.xy);
    float fade = clamp(1.0 - (distanceFromCenter - (centerOpacityExtent.w - fadeParams.x)) / fadeParams.x, 0.0, 1.0);
    float a = centerOpacityExtent.z * fade;
    if (a < 0.01) discard;
    outColor = vec4(vec3(vShade), a);
}";

            // First draw only the nearest visible cloud surfaces into depth. The following
            // translucent pass then shades just those surfaces, avoiding back/inner-face
            // overdraw and the order-dependent checker pattern of a transparent closed mesh.
            string depthFsCode = @"#version 450
layout(location=0) in vec3 vWorldPosition;
layout(set=1, binding=0) uniform CloudParams {
    vec4 centerOpacityExtent;
    vec4 fadeParams;
};
layout(location=0) out vec4 outColor;
void main() {
    float distanceFromCenter = length(vWorldPosition.xz - centerOpacityExtent.xy);
    float fade = clamp(1.0 - (distanceFromCenter - (centerOpacityExtent.w - fadeParams.x)) / fadeParams.x, 0.0, 1.0);
    if (centerOpacityExtent.z * fade < 0.01) discard;
    outColor = vec4(0.0);
}";

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));
            var depthFsSpirv = SpirvCompilation.CompileGlslToSpirv(depthFsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var depthShaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, depthFsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float3),
                new VertexElementDescription("aShade", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float1));
            var instanceLayout = new VertexLayoutDescription(
                new VertexElementDescription("iOffset", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2));
            instanceLayout.InstanceStepRate = 1;

            _cloudParamsLayout = factory.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("CloudParams", ResourceKind.UniformBuffer, ShaderStages.Fragment)));

            _cloudPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                BlendState = BlendStateDescription.SingleAlphaBlend,
                // Depth was already resolved by the cloud depth prepass.
                DepthStencilState = new DepthStencilStateDescription(true, false, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _cloudParamsLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout, instanceLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });
            _cloudDepthPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                // Alpha-zero output with alpha blending leaves the color target unchanged while
                // writing the closest visible cloud surface to depth.
                BlendState = BlendStateDescription.SingleAlphaBlend,
                DepthStencilState = new DepthStencilStateDescription(true, true, ComparisonKind.LessEqual),
                RasterizerState = new RasterizerStateDescription(FaceCullMode.Back, PolygonFillMode.Solid, FrontFace.CounterClockwise, true, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = new[] { _projViewLayout, _cloudParamsLayout },
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout, instanceLayout }, new[] { depthShaders[0], depthShaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });

            foreach (var layer in _cloudLayers)
            {
                layer.ParamsBuffer = factory.CreateBuffer(new BufferDescription(32, BufferUsage.UniformBuffer | BufferUsage.Dynamic));
                layer.ParamsSet = factory.CreateResourceSet(new ResourceSetDescription(_cloudParamsLayout, layer.ParamsBuffer));
                layer.InstanceScratch = new float[layer.InstanceCapacity * 2];
                layer.InstanceBuffer = factory.CreateBuffer(new BufferDescription(
                    (uint)(layer.InstanceScratch.Length * sizeof(float)), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            }
        }

        // Generate a deterministic, hard-thresholded 32x32 coarse field for one layer. Different
        // seeds and thresholds keep the layers visually independent while retaining the sparse,
        // softly clustered puffs of the original field.
        private static bool[] GenerateCloudOccupancy(int seed, float coverageThreshold)
        {
            const int coarse = CloudCoarseSize;
            var rng = new Random(seed);

            var noise = new float[coarse * coarse];
            float totalAmp = 0f;
            for (int octave = 0; octave < 2; octave++)
            {
                int cell = 2 << octave; // lattice spacing: 2, 4 coarse cells
                float amp = 1f / (1 << octave);
                totalAmp += amp;
                int stride = coarse / cell + 2;
                var lat = new float[stride * stride];
                for (int i = 0; i < lat.Length; i++) lat[i] = (float)rng.NextDouble();
                for (int y = 0; y < coarse; y++)
                {
                    int gy = y / cell;
                    float ty = (y % cell) / (float)cell;
                    float sy = ty * ty * (3f - 2f * ty);
                    for (int x = 0; x < coarse; x++)
                    {
                        int gx = x / cell;
                        float tx = (x % cell) / (float)cell;
                        float sx = tx * tx * (3f - 2f * tx);
                        float v00 = lat[gy * stride + gx];
                        float v10 = lat[gy * stride + gx + 1];
                        float v01 = lat[(gy + 1) * stride + gx];
                        float v11 = lat[(gy + 1) * stride + gx + 1];
                        float top = v00 + (v10 - v00) * sx;
                        float bot = v01 + (v11 - v01) * sx;
                        noise[y * coarse + x] += (top + (bot - top) * sy) * amp;
                    }
                }
            }

            var occupancy = new bool[coarse * coarse];
            for (int y = 0; y < coarse; y++)
            {
                for (int x = 0; x < coarse; x++)
                {
                    float v = Math.Clamp(noise[y * coarse + x] / totalAmp, 0f, 1f);
                    occupancy[y * coarse + x] = v > coverageThreshold;
                }
            }
            return occupancy;
        }

        // Build independent closed, shaded prisms for each altitude. Neighboring side faces are
        // omitted where another puff reaches the same height; exposed height steps remain visible.
        // Neighbor lookup wraps so repeated tile boundaries join consistently.
        private void RebuildCloudGeometry(int seed, CloudWeatherProfile profile)
        {
            var settings = CloudProfileSettings[(int)profile];
            for (int i = 0; i < _cloudLayers.Length; i++)
            {
                var layer = _cloudLayers[i];
                var layerSettings = settings[i];
                layer.CoverageThreshold = layerSettings.CoverageThreshold;
                layer.MinHeight = layerSettings.MinHeight;
                layer.MaxHeight = layerSettings.MaxHeight;
                layer.Opacity = layerSettings.Opacity;
                RebuildCloudLayerGeometry(layer, unchecked(seed ^ layer.SeedSalt));
            }
            UploadCloudShadowMask();
        }

        private void UpdateCloudWeatherProfile()
        {
            long dayIndex = GetMidnightAlignedWeatherDayIndex(_hud.WorldTime);
            if (_cloudWeatherDayIndex == dayIndex) return;

            int profileIndex = GetUniformCloudWeatherProfileIndex(_cloudSeed, dayIndex);
            var profile = (CloudWeatherProfile)profileIndex;
            int cloudWeatherSeed = unchecked(_cloudSeed ^ (int)0xC10D5EEDu);
            int daySeed = unchecked(_cloudSeed ^ (int)HashFogDay(cloudWeatherSeed, dayIndex));
            RebuildCloudGeometry(daySeed, profile);
            _cloudWeatherProfile = profile;
            _cloudWeatherDayIndex = dayIndex;
        }

        private static int GetUniformCloudWeatherProfileIndex(int worldSeed, long dayIndex)
        {
            // Rejection sampling avoids modulo bias while keeping the roll deterministic.
            const uint acceptedRollCount = 4_294_967_292u; // largest multiple of six below 2^32
            uint attempt = 0;
            uint roll;
            do
            {
                int rollSeed = unchecked((worldSeed ^ (int)0xC10D5EEDu) + (int)(attempt * 0x9E3779B9u));
                roll = HashFogDay(rollSeed, dayIndex);
                attempt++;
            }
            while (roll >= acceptedRollCount);

            return (int)(roll % 6u);
        }

        private void RebuildCloudLayerGeometry(CloudLayer layer, int seed)
        {
            var occupied = GenerateCloudOccupancy(seed, layer.CoverageThreshold);
            layer.Occupancy = occupied;
            var heights = new int[occupied.Length];
            var heightRng = new Random(unchecked(seed * 397 ^ 0x5F3759DF));
            for (int i = 0; i < occupied.Length; i++)
                if (occupied[i]) heights[i] = layer.MinHeight + heightRng.Next(layer.MaxHeight - layer.MinHeight + 1);

            int HeightAt(int x, int z)
            {
                int wrappedX = (x % CloudCoarseSize + CloudCoarseSize) % CloudCoarseSize;
                int wrappedZ = (z % CloudCoarseSize + CloudCoarseSize) % CloudCoarseSize;
                int index = wrappedZ * CloudCoarseSize + wrappedX;
                return occupied[index] ? heights[index] : 0;
            }

            var vertices = new List<float>(CloudCoarseSize * CloudCoarseSize * 32);
            var indices = new List<ushort>(CloudCoarseSize * CloudCoarseSize * 48);
            void AddQuad(float x0, float y0, float z0, float x1, float y1, float z1,
                float x2, float y2, float z2, float x3, float y3, float z3, float shade)
            {
                int first = vertices.Count / 4;
                vertices.Add(x0); vertices.Add(y0); vertices.Add(z0); vertices.Add(shade);
                vertices.Add(x1); vertices.Add(y1); vertices.Add(z1); vertices.Add(shade);
                vertices.Add(x2); vertices.Add(y2); vertices.Add(z2); vertices.Add(shade);
                vertices.Add(x3); vertices.Add(y3); vertices.Add(z3); vertices.Add(shade);
                indices.Add((ushort)first); indices.Add((ushort)(first + 1)); indices.Add((ushort)(first + 2));
                indices.Add((ushort)first); indices.Add((ushort)(first + 2)); indices.Add((ushort)(first + 3));
            }

            for (int z = 0; z < CloudCoarseSize; z++)
            for (int x = 0; x < CloudCoarseSize; x++)
            {
                int height = HeightAt(x, z);
                if (height == 0) continue;
                float x0 = x * CloudCellSize;
                float x1 = x0 + CloudCellSize;
                float z0 = z * CloudCellSize;
                float z1 = z0 + CloudCellSize;
                float bottom = layer.WorldY;
                float top = bottom + height;

                AddQuad(x0, top, z0, x0, top, z1, x1, top, z1, x1, top, z0, 1.00f);
                AddQuad(x0, bottom, z1, x0, bottom, z0, x1, bottom, z0, x1, bottom, z1, 0.82f);

                int east = HeightAt(x + 1, z);
                if (east < height)
                    AddQuad(x1, bottom + east, z0, x1, top, z0,
                        x1, top, z1, x1, bottom + east, z1, 0.88f);
                int west = HeightAt(x - 1, z);
                if (west < height)
                    AddQuad(x0, bottom + west, z1, x0, top, z1,
                        x0, top, z0, x0, bottom + west, z0, 0.88f);
                int south = HeightAt(x, z + 1);
                if (south < height)
                    AddQuad(x1, bottom + south, z1, x1, top, z1,
                        x0, top, z1, x0, bottom + south, z1, 0.90f);
                int north = HeightAt(x, z - 1);
                if (north < height)
                    AddQuad(x0, bottom + north, z0, x0, top, z0,
                        x1, top, z0, x1, bottom + north, z0, 0.90f);
            }

            if (layer.VertexBuffer != null) _gd.DisposeWhenIdle(layer.VertexBuffer);
            if (layer.IndexBuffer != null) _gd.DisposeWhenIdle(layer.IndexBuffer);
            layer.VertexBuffer = _gd.ResourceFactory.CreateBuffer(new BufferDescription(
                (uint)Math.Max(vertices.Count * sizeof(float), 16), BufferUsage.VertexBuffer));
            layer.IndexBuffer = _gd.ResourceFactory.CreateBuffer(new BufferDescription(
                (uint)Math.Max(indices.Count * sizeof(ushort), sizeof(ushort)), BufferUsage.IndexBuffer));
            if (vertices.Count > 0) _gd.UpdateBuffer(layer.VertexBuffer, 0, vertices.ToArray());
            if (indices.Count > 0) _gd.UpdateBuffer(layer.IndexBuffer, 0, indices.ToArray());
            layer.IndexCount = indices.Count;
        }

        private void UploadCloudShadowMask()
        {
            Array.Clear(_fogParams, FogParamsValueCount, _fogParams.Length - FogParamsValueCount);
            int layerCount = Math.Min(_cloudLayers.Length, CloudShadowLayerCount);
            for (int layerIndex = 0; layerIndex < layerCount; layerIndex++)
            {
                bool[] occupancy = _cloudLayers[layerIndex].Occupancy;
                for (int z = 0; z < CloudCoarseSize; z++)
                {
                    // One uint holds this row's 32 binary occupancy cells.
                    uint rowBits = 0;
                    for (int x = 0; x < CloudCoarseSize; x++)
                    {
                        int cell = z * CloudCoarseSize + x;
                        if (cell < occupancy.Length && occupancy[cell]) rowBits |= 1u << x;
                    }

                    int packedRow = layerIndex * CloudCoarseSize + z;
                    int packedFloat = FogParamsValueCount + packedRow;
                    _fogParams[packedFloat] = BitConverter.Int32BitsToSingle(unchecked((int)rowBits));
                }
            }
        }

        // Generates the green+water "earth seen from above" texture (noise blob walkers again):
        // green land with blue water patches and lighter coastline, seeded per world.
        private static byte[] GenerateWorldPlaneTexture(int seed)
        {
            const int size = 256;
            const int cols = size;
            const int rows = size;
            var mask = new byte[cols * rows];
            int CellIndex(int x, int y) => y * cols + x;
            var rng = new Random(seed * 7 + 13);

            void StampSquare(int x, int y, int half)
            {
                for (int oy = -half; oy <= half; oy++)
                for (int ox = -half; ox <= half; ox++)
                {
                    int nx = x + ox, ny = y + oy;
                    if (nx < 1 || ny < 1 || nx >= cols - 1 || ny >= rows - 1) continue;
                    mask[CellIndex(nx, ny)] = 1;
                }
            }

            // Water blobs (blue) on green land. Bigger patches + small lakes.
            for (int i = 0; i < 10; i++)
            {
                int x = 4 + rng.Next(cols - 8);
                int y = 4 + rng.Next(rows - 8);
                int half = 2 + rng.Next(6);
                int steps = 4 + rng.Next(12);
                for (int s = 0; s < steps; s++)
                {
                    StampSquare(x, y, half);
                    x = Math.Max(2, Math.Min(cols - 3, x + rng.Next(5) - 2));
                    y = Math.Max(2, Math.Min(rows - 3, y + rng.Next(5) - 2));
                }
            }
            for (int i = 0; i < 30; i++)
            {
                int x = 2 + rng.Next(cols - 4);
                int y = 2 + rng.Next(rows - 4);
                StampSquare(x, y, 1 + rng.Next(2));
            }

            var rgba = new byte[size * size * 4];
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < cols; x++)
            {
                bool water = mask[CellIndex(x, y)] != 0;
                // land: green; water: blue; coastline slightly lighter.
                byte r = (byte)(water ? 40 : 60);
                byte g = (byte)(water ? 110 : 150);
                byte b = (byte)(water ? 180 : 60);
                int dst = (y * size + x) * 4;
                rgba[dst] = r; rgba[dst + 1] = g; rgba[dst + 2] = b; rgba[dst + 3] = 255;
            }
            return rgba;
        }


        // Draws the "world from above" plane when the player is high: a giant flat green+water
        // textured quad at WorldPlaneY, using the WIDE-far matrix. Drawn BEFORE the world with
        // depth disabled, so real terrain always paints over it - it only shows in the distance,
        // mimicking looking down on a distant earth. Fades away as the player descends.
        private void DrawWorldPlane(CommandList cl)
        {
            if (_worldPlanePipeline == null || _worldPlaneVertexBuffer == null || !_cameraPosition.HasValue) return;
            var cam = _cameraPosition.Value;
            // Only show when the camera is well above the fake earth altitude.
            double alt = cam.Y - WorldPlaneY;
            if (alt < WorldPlaneShowThreshold) return;
            float fade = (float)Math.Clamp((alt - WorldPlaneShowThreshold) / 60.0, 0.0, 1.0);
            if (fade <= 0.01f) return;

            float extent = Math.Max(_cloudFarPlane * 1.5f, 1536f);
            float camX = (float)(cam.X - _renderOriginX);
            float camZ = (float)(cam.Z - _renderOriginZ);
            double phaseX = cam.X - Math.Floor(cam.X / 256.0) * 256.0;
            double phaseZ = cam.Z - Math.Floor(cam.Z / 256.0) * 256.0;
            float y = WorldPlaneY;
            float u0 = (float)(phaseX / 256.0), u1 = u0 + extent * 2f / 256f;
            float v0 = (float)(phaseZ / 256.0), v1 = v0 + extent * 2f / 256f;

            float[] verts =
            {
                camX - extent, y - _renderOriginY, camZ - extent, u0, v0,
                camX + extent, y - _renderOriginY, camZ - extent, u1, v0,
                camX + extent, y - _renderOriginY, camZ + extent, u1, v1,
                camX - extent, y - _renderOriginY, camZ + extent, u0, v1,
            };
            _gd.UpdateBuffer(_worldPlaneVertexBuffer, 0, verts);

            cl.SetPipeline(_worldPlanePipeline);
            cl.SetGraphicsResourceSet(0, _cloudMatrixSet ?? _projViewSet);
            if (_worldPlaneTextureSet != null) cl.SetGraphicsResourceSet(1, _worldPlaneTextureSet);
            cl.SetVertexBuffer(0, _worldPlaneVertexBuffer);
            cl.SetIndexBuffer(_worldPlaneIndexBuffer, IndexFormat.UInt16);
            cl.DrawIndexed(6, 1, 0, 0, 0);
        }

        // Draw repeated static mesh tiles around the camera. Tile origins scroll continuously
        // with the cloud drift; fragment-space radial fade keeps the horizon soft without
        // rebuilding the puff geometry each frame.
        private void UpdateCloudScroll()
        {
            UpdateCloudWeatherProfile();

            float now = (float)_cloudClock.Elapsed.TotalSeconds;
            float deltaTime = Math.Max(0f, now - _lastCloudTime);
            _lastCloudTime = now;

            foreach (var layer in _cloudLayers)
            {
                layer.ScrollU = (float)Math.IEEERemainder(layer.ScrollU + layer.DriftUPerSecond * deltaTime, 1.0);
                layer.ScrollV = (float)Math.IEEERemainder(layer.ScrollV + layer.DriftVPerSecond * deltaTime, 1.0);
            }
        }

        private void DrawClouds(CommandList cl)
        {
            if (_cloudPipeline == null || _cloudDepthPipeline == null || !_cameraPosition.HasValue) return;

            float extent = Math.Max(_farPlane, 768f);
            double absoluteCamX = _cameraPosition.Value.X;
            double absoluteCamZ = _cameraPosition.Value.Z;
            float camX = (float)(absoluteCamX - _renderOriginX);
            float camZ = (float)(absoluteCamZ - _renderOriginZ);

            int tileRadius = (int)Math.Ceiling(extent / CloudTileSize) + 1;
            int side = tileRadius * 2 + 1;
            int instanceCount = side * side;

            // Prepare every layer's unique dynamic data before recording draws. No instance or
            // uniform buffer is rewritten between commands that reference it.
            foreach (var layer in _cloudLayers)
            {
                if (layer.IndexCount == 0 || layer.VertexBuffer == null || layer.IndexBuffer == null
                    || layer.InstanceBuffer == null || layer.ParamsBuffer == null) continue;

                // The field moves opposite the old texture-scroll direction. Whole-tile wrapping
                // is seamless because every instance repeats this layer's own seeded occupancy.
                float driftX = -layer.ScrollU * CloudTileSize;
                float driftZ = -layer.ScrollV * CloudTileSize;

                if (instanceCount > layer.InstanceCapacity)
                {
                    int newCapacity = 1;
                    while (newCapacity < instanceCount) newCapacity <<= 1;
                    _gd.DisposeWhenIdle(layer.InstanceBuffer);
                    layer.InstanceCapacity = newCapacity;
                    layer.InstanceScratch = new float[newCapacity * 2];
                    layer.InstanceBuffer = _gd.ResourceFactory.CreateBuffer(new BufferDescription(
                        (uint)(layer.InstanceScratch.Length * sizeof(float)), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
                }

                double centerTileX = Math.Floor((absoluteCamX - driftX) / CloudTileSize);
                double centerTileZ = Math.Floor((absoluteCamZ - driftZ) / CloudTileSize);
                int instance = 0;
                for (int z = -tileRadius; z <= tileRadius; z++)
                for (int x = -tileRadius; x <= tileRadius; x++)
                {
                    layer.InstanceScratch[instance * 2] = (float)((centerTileX + x) * CloudTileSize + driftX - _renderOriginX);
                    layer.InstanceScratch[instance * 2 + 1] = (float)((centerTileZ + z) * CloudTileSize + driftZ - _renderOriginZ);
                    instance++;
                }
                _gd.UpdateBuffer(layer.InstanceBuffer, 0, layer.InstanceScratch);

                layer.Params[0] = camX;
                layer.Params[1] = camZ;
                // The shared opacity drives both the depth prepass cutoff and the color pass.
                layer.Params[2] = layer.Opacity * Math.Max(_nightSkyDim, 0.02f)
                    * (1f - _fogWeatherStrength);
                layer.Params[3] = extent;
                layer.Params[4] = CloudFadeWidth;
                layer.Params[5] = CloudTileSize;
                layer.Params[6] = 0f;
                layer.Params[7] = 0f;
                _gd.UpdateBuffer(layer.ParamsBuffer, 0, layer.Params);
            }

            // One shared prepass across all cloud layers resolves the nearest cloud surface
            // against terrain before any translucent cloud color is submitted. This prevents
            // layer order and the back faces of closed puff meshes from creating sort artifacts.
            cl.SetPipeline(_cloudDepthPipeline);
            cl.SetGraphicsResourceSet(0, _projViewSet);
            foreach (var layer in _cloudLayers)
            {
                if (layer.IndexCount == 0 || layer.VertexBuffer == null || layer.IndexBuffer == null
                    || layer.InstanceBuffer == null || layer.ParamsSet == null) continue;
                cl.SetGraphicsResourceSet(1, layer.ParamsSet);
                cl.SetVertexBuffer(0, layer.VertexBuffer);
                cl.SetVertexBuffer(1, layer.InstanceBuffer);
                cl.SetIndexBuffer(layer.IndexBuffer, IndexFormat.UInt16);
                cl.DrawIndexed((uint)layer.IndexCount, (uint)instanceCount, 0, 0, 0);
            }

            cl.SetPipeline(_cloudPipeline);
            cl.SetGraphicsResourceSet(0, _projViewSet);
            foreach (var layer in _cloudLayers)
            {
                if (layer.IndexCount == 0 || layer.VertexBuffer == null || layer.IndexBuffer == null
                    || layer.InstanceBuffer == null || layer.ParamsSet == null) continue;
                cl.SetGraphicsResourceSet(1, layer.ParamsSet);
                cl.SetVertexBuffer(0, layer.VertexBuffer);
                cl.SetVertexBuffer(1, layer.InstanceBuffer);
                cl.SetIndexBuffer(layer.IndexBuffer, IndexFormat.UInt16);
                cl.DrawIndexed((uint)layer.IndexCount, (uint)instanceCount, 0, 0, 0);
            }
        }

        // Pixel-art colour-INVERTING crosshair. The blend is SUBTRACT: out = src - dst = white -
        // background, so the crosshair is always the exact inverse of what's behind it. The
        // geometry is four 2px-thick rectangles in NDC; integer pixel coords keep the edges crisp.
        private void CreateCrosshairPipeline(ResourceFactory factory)
        {
            string vsCode = @"#version 450
layout(location=0) in vec2 aPosition;
void main() { gl_Position = vec4(aPosition, 0.0, 1.0); }";
            string fsCode = @"#version 450
layout(location=0) out vec4 outColor;
void main() { outColor = vec4(1.0); }";

            var vsSpirv = SpirvCompilation.CompileGlslToSpirv(vsCode, "main", ShaderStages.Vertex, GlslCompileOptions.Default);
            var fsSpirv = SpirvCompilation.CompileGlslToSpirv(fsCode, "main", ShaderStages.Fragment, GlslCompileOptions.Default);
            var shaders = factory.CreateFromSpirv(
                new ShaderDescription(ShaderStages.Vertex, vsSpirv.SpirvBytes, "main"),
                new ShaderDescription(ShaderStages.Fragment, fsSpirv.SpirvBytes, "main"));

            var vertexLayout = new VertexLayoutDescription(
                new VertexElementDescription("aPosition", VertexElementSemantic.TextureCoordinate, VertexElementFormat.Float2));

            _crosshairPipeline = factory.CreateGraphicsPipeline(new GraphicsPipelineDescription()
            {
                // out = src - dst: white minus the background = its exact inverse.
                BlendState = new BlendStateDescription(RgbaFloat.White, false, new BlendAttachmentDescription(
                    true,
                    BlendFactor.One, BlendFactor.One, BlendFunction.Subtract,
                    BlendFactor.One, BlendFactor.One, BlendFunction.Subtract)),
                DepthStencilState = DepthStencilStateDescription.Disabled,
                RasterizerState = new RasterizerStateDescription(FaceCullMode.None, PolygonFillMode.Solid, FrontFace.CounterClockwise, false, false),
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ResourceLayouts = Array.Empty<ResourceLayout>(),
                ShaderSet = new ShaderSetDescription(new[] { vertexLayout }, new[] { shaders[0], shaders[1] }),
                Outputs = _sc.Framebuffer.OutputDescription
            });

            _crosshairVertexBuffer = factory.CreateBuffer(new BufferDescription(
                4 * 4 * 2 * sizeof(float), BufferUsage.VertexBuffer | BufferUsage.Dynamic));
            _crosshairIndexBuffer = factory.CreateBuffer(new BufferDescription(
                4 * 6 * sizeof(ushort), BufferUsage.IndexBuffer));
            var idx = new ushort[4 * 6];
            for (int q = 0; q < 4; q++)
            {
                int b = q * 4;
                int o = q * 6;
                idx[o] = (ushort)b; idx[o + 1] = (ushort)(b + 1); idx[o + 2] = (ushort)(b + 2);
                idx[o + 3] = (ushort)b; idx[o + 4] = (ushort)(b + 2); idx[o + 5] = (ushort)(b + 3);
            }
            _gd.UpdateBuffer(_crosshairIndexBuffer, 0, idx);
        }

        // First-person hand: the player's right arm rendered in CAMERA space with depth off so
        // it's always visible like MC's hand. The shoulder sits off-screen up-right and the arm
        // angles down toward the camera, so the HAND lands in the bottom-right quadrant.
    }
}
