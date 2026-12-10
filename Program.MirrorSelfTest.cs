using System;
using System.IO;
using System.Numerics;
using Cubuild.Renderer;
using Veldrid;
using Veldrid.SPIRV;

namespace Cubuild
{
    public sealed partial class Program
    {
        private static void RunMirrorSelfTest()
        {
            string tempDirectory = Path.Combine(Path.GetTempPath(), "cubuild-mirror-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
            try
            {
                string settingsPath = Path.Combine(tempDirectory, "settings.json");
                var defaults = GameSettings.Load(settingsPath);
                if (!defaults.FancyReflections) throw new Exception("settings default");
                if (!defaults.AdvancedDiscoMechanics) throw new Exception("disco settings default");
                defaults.FancyReflections = true;
                defaults.AdvancedDiscoMechanics = true;
                defaults.Save(settingsPath);
                var loaded = GameSettings.Load(settingsPath);
                if (!loaded.FancyReflections) throw new Exception("settings round-trip");
                if (!loaded.AdvancedDiscoMechanics) throw new Exception("disco settings round-trip");
                if (VeldridRenderer.GetMirrorReflectionMode(false)
                    != VeldridRenderer.MirrorReflectionMode.BasicScreenSpace
                    || VeldridRenderer.GetMirrorReflectionMode(loaded.FancyReflections)
                    != VeldridRenderer.MirrorReflectionMode.FancyPlanar)
                    throw new Exception("reflection setting mode selection");
                if (VeldridRenderer.ClampFancyMirrorFaceCount(0) != 0
                    || VeldridRenderer.ClampFancyMirrorFaceCount(1) != 1
                    || VeldridRenderer.ClampFancyMirrorFaceCount(3) != 3
                    || VeldridRenderer.ClampFancyMirrorFaceCount(12) != 3)
                    throw new Exception("fancy reflection face budget");
                if (VeldridRenderer.MirrorSettingsFloatCount != 32
                    || VeldridRenderer.MirrorSettingsMatrixOffset != 16
                    || VeldridRenderer.MirrorSettingsBufferSizeBytes != 128
                    || VeldridRenderer.PlanarMirrorMinSize < 32
                    || VeldridRenderer.PlanarMirrorResolutionDivisor < 1
                    || VeldridRenderer.MirrorAlphaMode != 3u
                    || VeldridRenderer.MirrorAlphaSentinel != -300f
                    || VeldridRenderer.RealMirrorAlphaSentinel != -301f
                    || VeldridRenderer.RealMirrorAlphaByte != 254u)
                    throw new Exception("mirror shader/resource packing");
                ValidateProjectionAndFaceSelection();
                string expectedDataRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cubuild");
                if (!string.Equals(UserDataPaths.RootDirectory, expectedDataRoot, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(UserDataPaths.SettingsFile,
                        Path.Combine(expectedDataRoot, "settings.json"), StringComparison.OrdinalIgnoreCase))
                    throw new Exception("standard game settings path");
                ValidateMirrorShaderCompiles();
                ValidateWorldDiscoShaderCompiles();
                ValidateHeldDiscoShaderCompiles();
                ValidateSkyFragmentCompiles();
                const int auroraSeed = 12345;
                if (!VeldridRenderer.IsAuroraNight(17000, auroraSeed)                 // night 0, evening (guaranteed)
                    || !VeldridRenderer.IsAuroraNight(19000, auroraSeed)             // night 0, past midnight: same night
                    || !VeldridRenderer.IsAuroraNight(24000 + 2000, auroraSeed)      // night 0, before dawn: same night
                    || VeldridRenderer.IsAuroraNight(24000 + 17000, auroraSeed)      // night 1: unlucky for this seed
                    || VeldridRenderer.IsAuroraNight(2 * 24000 + 2000, auroraSeed)   // night 1, before dawn
                    || !VeldridRenderer.IsAuroraNight(7 * 24000 + 17000, auroraSeed) // night 7 (guaranteed)
                    || VeldridRenderer.IsAuroraNight(6 * 24000 + 17000, auroraSeed)  // night 6: unlucky for this seed
                    || !VeldridRenderer.IsAuroraNight(24 * 24000 + 17000, auroraSeed) // night 24: lucky 10% roll for this seed
                    || !VeldridRenderer.IsAuroraNight(25 * 24000 + 2000, auroraSeed)) // night 24, before dawn: same lucky night
                    throw new Exception("aurora night cycle (every 7th night + lucky 10%)");
                int luckyNights = 0;
                for (long night = 1; night < 7000; night++)
                {
                    if (night % 7 != 0 && VeldridRenderer.IsAuroraNight(night * 24000 + 18000, auroraSeed))
                        luckyNights++;
                }
                if (luckyNights < 480 || luckyNights > 720)
                    throw new Exception($"aurora lucky-night rate out of range: {luckyNights}/6000");

                BlockRegistry.LoadDefault();
                bool mirrorRemoved;
                try { BlockRegistry.GetId("mirror"); mirrorRemoved = false; }
                catch { mirrorRemoved = true; }
                if (!mirrorRemoved) throw new Exception("mirror block should be removed");
                int discoId = BlockRegistry.GetId("disco");
                if (!BlockRegistry.IsDisco(discoId) || BlockRegistry.IsMirror(discoId)
                    || !BlockRegistry.IsOpaque(discoId) || !BlockRegistry.IsSolid(discoId)
                    || BlockRegistry.MaterialOf(discoId) != "misc")
                    throw new Exception("disco material classification");

                var normals = new[]
                {
                    new Point3D(1, 0, 0), new Point3D(-1, 0, 0),
                    new Point3D(0, 1, 0), new Point3D(0, -1, 0),
                    new Point3D(0, 0, 1), new Point3D(0, 0, -1),
                };
                var expectedTile = BlockRegistry.FaceTexture(discoId, normals[0]);
                foreach (var normal in normals)
                {
                    var tile = BlockRegistry.FaceTexture(discoId, normal);
                    if (tile.X != expectedTile.X || tile.Y != expectedTile.Y
                        || tile.Width != expectedTile.Width || tile.Height != expectedTile.Height)
                        throw new Exception("mirror six-face atlas assignment");
                }
                var testFace = new MeshFace(Point3D.Zero, Point3D.Zero, Point3D.Zero, Point3D.Zero,
                    expectedTile, normals[0], Point3D.Zero, 1f, 1, 1, 15, 0, isMirror: true);
                if (!testFace.IsMirror) throw new Exception("mirror-face tag");
                var discoFace = new MeshFace(Point3D.Zero, Point3D.Zero, Point3D.Zero, Point3D.Zero,
                    expectedTile, normals[0], Point3D.Zero, 1f, 1, 1, 15, 0, isDisco: true);
                if (!discoFace.IsDisco || discoFace.IsMirror) throw new Exception("disco-face tag");

                if (!ProgramSaveCompatibility()) throw new Exception("pre-mirror v29 stock migration classification");

                BlockRegistry.LoadFromFolder("Assets/Data/Minecraft");
                bool classicMirrorRemoved;
                try { BlockRegistry.GetId("mirror"); classicMirrorRemoved = false; }
                catch { classicMirrorRemoved = true; }
                if (!classicMirrorRemoved) throw new Exception("Classic mirror catalog should be removed");

                int classicDiscoId = BlockRegistry.GetId("disco");
                if (!BlockRegistry.IsMinecraftMode || !BlockRegistry.IsDisco(classicDiscoId) || BlockRegistry.IsMirror(classicDiscoId)
                    || !BlockRegistry.IsOpaque(classicDiscoId) || !BlockRegistry.IsSolid(classicDiscoId))
                    throw new Exception("Classic disco catalog");

                Console.WriteLine("PASS mirror settings/mode/cap/material/faces/projection/resources/save-compat");
            }
            finally
            {
                if (File.Exists(Path.Combine(tempDirectory, "settings.json")))
                    File.Delete(Path.Combine(tempDirectory, "settings.json"));
                if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory);
            }

            static bool ProgramSaveCompatibility()
            {
                int current = BlockRegistry.StockCount;
                if (!Program.IsCompatiblePreMirrorStockCount(current - 1, current)
                    || !Program.IsCompatiblePreMirrorStockCount(current + 1, current)
                    || Program.IsCompatiblePreMirrorStockCount(current - 2, current)
                    || Program.IsCompatiblePreMirrorStockCount(current + 2, current)) return false;

                var faces = new byte[CustomBlockStore.FaceCount][];
                for (int face = 0; face < faces.Length; face++)
                {
                    faces[face] = new byte[CustomBlockStore.PixelBytes];
                    for (int pixel = 0; pixel < 256; pixel++)
                    {
                        int offset = pixel * 4;
                        faces[face][offset] = 128;
                        faces[face][offset + 1] = 160;
                        faces[face][offset + 2] = 192;
                        faces[face][offset + 3] = 255;
                    }
                }
                BlockRegistry.AppendCustomBlocks(new[]
                {
                    new CustomBlockRecord
                    {
                        Uid = "mirror-selftest-uid", Id = "mirror_selftest_custom",
                        DisplayName = "Mirror Selftest", Pixels = (byte[])faces[0].Clone(), Faces = faces,
                    },
                });
                var save = new WorldSave();
                save.Chunks.Add(new SavedChunk { Blocks = new[] { (byte)(current - 1) } });
                Program.RemapSavedBlockIds(save, current - 1, new[] { 0 });
                if (save.Chunks[0].Blocks[0] != current) return false;
                // Mirror-era saves (one extra appended stock ID): the removed Mirror tail
                // stock ID must migrate to the Disco Block (now the last stock ID).
                var mirrorEraSave = new WorldSave();
                mirrorEraSave.Chunks.Add(new SavedChunk { Blocks = new[] { (byte)current } });
                Program.RemapSavedBlockIds(mirrorEraSave, current + 1, new[] { 0 });
                return mirrorEraSave.Chunks[0].Blocks[0] == current - 1;
            }

            static void ValidateMirrorShaderCompiles()
            {
                string sourcePath = Path.Combine(Environment.CurrentDirectory, "Renderer", "VeldridRenderer.Mirrors.cs");
                string sourceFile = File.ReadAllText(sourcePath);
                const string startMarker = "const string fragmentCode = @\"";
                int start = sourceFile.IndexOf(startMarker, StringComparison.Ordinal);
                if (start < 0) throw new Exception("mirror shader source marker");
                start += startMarker.Length;
                int end = sourceFile.IndexOf("\";", start, StringComparison.Ordinal);
                if (end < 0) throw new Exception("mirror shader source terminator");
                string fragmentSource = sourceFile[start..end];
                if (!fragmentSource.Contains("uniform MirrorSettings", StringComparison.Ordinal)
                    || !fragmentSource.Contains("mat4 reflectedProjView;", StringComparison.Ordinal)
                    || !fragmentSource.Contains("uMirrorScene", StringComparison.Ordinal)
                    || !fragmentSource.Contains("planarHit", StringComparison.Ordinal)
                    || !fragmentSource.Contains("vColor.a > -300.5", StringComparison.Ordinal))
                    throw new Exception("planar reflection shader contract");
                var compiled = SpirvCompilation.CompileGlslToSpirv(fragmentSource, "main",
                    ShaderStages.Fragment, GlslCompileOptions.Default);
                if (compiled.SpirvBytes.Length == 0) throw new Exception("mirror fragment shader compilation");

                if (!GraphicsDevice.IsBackendSupported(GraphicsBackend.Direct3D11))
                    throw new Exception("D3D11 mirror shader selftest requires a supported Direct3D 11 device");
                var options = new GraphicsDeviceOptions(false, PixelFormat.D24_UNorm_S8_UInt, false,
                    ResourceBindingModel.Improved, true, true);
                // No swapchain/window is created; shader creation runs the actual D3D11 HLSL compiler.
                using var graphicsDevice = GraphicsDevice.CreateD3D11(options);
                using var d3dShader = graphicsDevice.ResourceFactory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Fragment, compiled.SpirvBytes, "main"));
                Console.WriteLine("PASS headless D3D11 mirror fragment shader compilation");
            }

            static void ValidateWorldDiscoShaderCompiles()
            {
                string sourcePath = Path.Combine(Environment.CurrentDirectory, "Renderer", "VeldridRenderer.Pipelines.cs");
                string sourceFile = File.ReadAllText(sourcePath);
                const string startMarker = "string fsCode = @\"";
                int start = sourceFile.IndexOf(startMarker, StringComparison.Ordinal);
                if (start < 0) throw new Exception("world shader source marker");
                start += startMarker.Length;
                int end = sourceFile.IndexOf("\";", start, StringComparison.Ordinal);
                if (end < 0) throw new Exception("world shader source terminator");
                string fragmentSource = sourceFile[start..end];
                if (!fragmentSource.Contains("vec3 discoColor(", StringComparison.Ordinal)
                    || !fragmentSource.Contains("discoColor(fogColor.w", StringComparison.Ordinal)
                    || !fragmentSource.Contains("float discoFractal(", StringComparison.Ordinal)
                    || !fragmentSource.Contains("floor(faceUv * 16.0)", StringComparison.Ordinal)
                    || !fragmentSource.Contains("ivec3 absBlock, uint faceDirection", StringComparison.Ordinal)
                    || !fragmentSource.Contains("discoHash(vec3(absBlock)", StringComparison.Ordinal)
                    || !fragmentSource.Contains("if (cameraPos.w > 0.5)", StringComparison.Ordinal))
                    throw new Exception("disco world shader contract");
                var compiled = SpirvCompilation.CompileGlslToSpirv(fragmentSource, "main",
                    ShaderStages.Fragment, GlslCompileOptions.Default);
                if (compiled.SpirvBytes.Length == 0) throw new Exception("world fragment shader compilation");

                if (!GraphicsDevice.IsBackendSupported(GraphicsBackend.Direct3D11))
                    throw new Exception("D3D11 world shader selftest requires a supported Direct3D 11 device");
                var options = new GraphicsDeviceOptions(false, PixelFormat.D24_UNorm_S8_UInt, false,
                    ResourceBindingModel.Improved, true, true);
                using var graphicsDevice = GraphicsDevice.CreateD3D11(options);
                using var d3dShader = graphicsDevice.ResourceFactory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Fragment, compiled.SpirvBytes, "main"));
                Console.WriteLine("PASS headless D3D11 world disco fragment shader compilation");
            }

            static void ValidateHeldDiscoShaderCompiles()
            {
                string sourcePath = Path.Combine(Environment.CurrentDirectory, "Renderer", "VeldridRenderer.Pipelines.cs");
                string sourceFile = File.ReadAllText(sourcePath);
                const string startMarker = "string heldFsCode = @\"";
                int start = sourceFile.IndexOf(startMarker, StringComparison.Ordinal);
                if (start < 0) throw new Exception("held disco shader source marker");
                start += startMarker.Length;
                int end = sourceFile.IndexOf("\";", start, StringComparison.Ordinal);
                if (end < 0) throw new Exception("held disco shader source terminator");
                string fragmentSource = sourceFile[start..end];
                if (!fragmentSource.Contains("vec4 disco;", StringComparison.Ordinal)
                    || !fragmentSource.Contains("if (disco.x > 0.5)", StringComparison.Ordinal)
                    || !fragmentSource.Contains("heldDiscoColor(", StringComparison.Ordinal))
                    throw new Exception("held disco shader contract");
                var compiled = SpirvCompilation.CompileGlslToSpirv(fragmentSource, "main",
                    ShaderStages.Fragment, GlslCompileOptions.Default);
                if (compiled.SpirvBytes.Length == 0) throw new Exception("held disco fragment shader compilation");

                if (!GraphicsDevice.IsBackendSupported(GraphicsBackend.Direct3D11))
                    throw new Exception("D3D11 held disco shader selftest requires a supported Direct3D 11 device");
                var options = new GraphicsDeviceOptions(false, PixelFormat.D24_UNorm_S8_UInt, false,
                    ResourceBindingModel.Improved, true, true);
                using var graphicsDevice = GraphicsDevice.CreateD3D11(options);
                using var d3dShader = graphicsDevice.ResourceFactory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Fragment, compiled.SpirvBytes, "main"));
                Console.WriteLine("PASS headless D3D11 held disco fragment shader compilation");
            }

            static void ValidateSkyFragmentCompiles()
            {
                string sourcePath = Path.Combine(Environment.CurrentDirectory, "Renderer", "VeldridRenderer.Pipelines.cs");
                string sourceFile = File.ReadAllText(sourcePath);
                const string rayMarker = "layout(location=0) in vec3 vRayDirection;";
                int rayIdx = sourceFile.IndexOf(rayMarker, StringComparison.Ordinal);
                if (rayIdx < 0) throw new Exception("sky shader source marker");
                string beforeRay = sourceFile.Substring(0, rayIdx);
                int start = beforeRay.LastIndexOf("#version 450");
                if (start < 0) throw new Exception("sky shader source marker");
                int end = sourceFile.IndexOf("\";", start, StringComparison.Ordinal);
                if (end < 0) throw new Exception("sky shader source terminator");
                string fragmentSource = sourceFile[start..end];
                if (!fragmentSource.Contains("vec4 aurora;", StringComparison.Ordinal)
                    || !fragmentSource.Contains("if (aurora.w > 0.0)", StringComparison.Ordinal)
                    || !fragmentSource.Contains("col = col + auroraCol;", StringComparison.Ordinal))
                    throw new Exception("aurora sky shader contract");
                var compiled = SpirvCompilation.CompileGlslToSpirv(fragmentSource, "main",
                    ShaderStages.Fragment, GlslCompileOptions.Default);
                if (compiled.SpirvBytes.Length == 0) throw new Exception("sky fragment shader compilation");

                if (!GraphicsDevice.IsBackendSupported(GraphicsBackend.Direct3D11))
                    throw new Exception("D3D11 sky shader selftest requires a supported Direct3D 11 device");
                var options = new GraphicsDeviceOptions(false, PixelFormat.D24_UNorm_S8_UInt, false,
                    ResourceBindingModel.Improved, true, true);
                using var graphicsDevice = GraphicsDevice.CreateD3D11(options);
                using var d3dShader = graphicsDevice.ResourceFactory.CreateFromSpirv(
                    new ShaderDescription(ShaderStages.Fragment, compiled.SpirvBytes, "main"));
                Console.WriteLine("PASS headless D3D11 aurora sky fragment shader compilation");
            }

            static void ValidateProjectionAndFaceSelection()
            {
                var projection = Matrix4x4.CreatePerspectiveFieldOfView((float)(Math.PI / 2.0), 1f, 0.1f, 100f);
                var view = Matrix4x4.CreateLookAt(new Vector3(0f, 0f, 3f), Vector3.Zero, Vector3.UnitY);
                var viewProjection = view * projection;
                if (!VeldridRenderer.TryProjectMirrorUv(viewProjection, Vector3.Zero, out var centerUv)
                    || Math.Abs(centerUv.X - 0.5f) > 1e-5f || Math.Abs(centerUv.Y - 0.5f) > 1e-5f)
                    throw new Exception("mirror projection center");
                if (VeldridRenderer.TryProjectMirrorUv(viewProjection, new Vector3(0f, 0f, 4f), out _)
                    || VeldridRenderer.TryProjectMirrorUv(viewProjection, new Vector3(100f, 0f, 0f), out _))
                    throw new Exception("mirror projection rejects behind/offscreen samples");

                var cell = new Vector3(7f, 12f, -5f);
                var normals = new[]
                {
                    Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY,
                    -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ,
                };
                var directions = new uint[] { 1u, 2u, 3u, 4u, 5u, 6u };
                for (int i = 0; i < normals.Length; i++)
                {
                    var facePoint = cell + new Vector3(0.5f) + normals[i] * 0.5f;
                    if (!VeldridRenderer.MirrorFaceMatches(facePoint, directions[i], cell, directions[i])
                        || VeldridRenderer.MirrorFaceMatches(facePoint, directions[i], cell, directions[i] % 6u + 1u))
                        throw new Exception("mirror face cell/direction selection");
                }

                var meshFaces = new MeshFace[normals.Length];
                for (int i = 0; i < normals.Length; i++)
                {
                    var normal = new Point3D(normals[i].X, normals[i].Y, normals[i].Z);
                    meshFaces[i] = new MeshFace(Point3D.Zero, Point3D.Zero, Point3D.Zero, Point3D.Zero,
                        new TextureRect(0, 0, 16, 16), normal,
                        new Point3D(cell.X, cell.Y, cell.Z), 1f, 1, 1, 15, 0, isMirror: true);
                }
                var descriptors = VeldridRenderer.BuildMirrorFaceDescriptors(meshFaces);
                if (descriptors.Length != normals.Length)
                    throw new Exception("mirror descriptor extraction count");
                for (int i = 0; i < descriptors.Length; i++)
                {
                    if (descriptors[i].FaceDirection != directions[i])
                        throw new Exception("mirror descriptor face-direction encoding");
                }

                // vec4 options + three vec4 face records + mat4, all std140-aligned.
                int settingsBytes = VeldridRenderer.MirrorSettingsFloatCount * sizeof(float);
                if (settingsBytes != VeldridRenderer.MirrorSettingsBufferSizeBytes
                    || VeldridRenderer.MirrorSettingsMatrixOffset * sizeof(float) != 64
                    || settingsBytes - VeldridRenderer.MirrorSettingsMatrixOffset * sizeof(float) != 64)
                    throw new Exception("mirror settings std140 layout");
            }
        }
    }
}
