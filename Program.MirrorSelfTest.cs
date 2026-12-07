using System;
using System.IO;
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
                var defaults = AlternateTimelineSettings.Load(settingsPath);
                if (defaults.FancyReflections) throw new Exception("settings default");
                defaults.FancyReflections = true;
                defaults.Save(settingsPath);
                var loaded = AlternateTimelineSettings.Load(settingsPath);
                if (!loaded.FancyReflections) throw new Exception("settings round-trip");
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
                if (!string.Equals(UserDataPaths.SettingsFile,
                    Path.Combine(UserDataPaths.RootDirectory, "settings.json"), StringComparison.OrdinalIgnoreCase))
                    throw new Exception("isolated settings path");
                ValidateMirrorShaderCompiles();

                BlockRegistry.LoadDefault();
                int mirrorId = BlockRegistry.GetId("mirror");
                if (!BlockRegistry.IsMirror(mirrorId) || !BlockRegistry.IsOpaque(mirrorId)
                    || !BlockRegistry.IsSolid(mirrorId) || BlockRegistry.MaterialOf(mirrorId) != "misc")
                    throw new Exception("mirror material classification");

                var normals = new[]
                {
                    new Point3D(1, 0, 0), new Point3D(-1, 0, 0),
                    new Point3D(0, 1, 0), new Point3D(0, -1, 0),
                    new Point3D(0, 0, 1), new Point3D(0, 0, -1),
                };
                var expectedTile = BlockRegistry.FaceTexture(mirrorId, normals[0]);
                foreach (var normal in normals)
                {
                    var tile = BlockRegistry.FaceTexture(mirrorId, normal);
                    if (tile.X != expectedTile.X || tile.Y != expectedTile.Y
                        || tile.Width != expectedTile.Width || tile.Height != expectedTile.Height)
                        throw new Exception("mirror six-face atlas assignment");
                }
                var testFace = new MeshFace(Point3D.Zero, Point3D.Zero, Point3D.Zero, Point3D.Zero,
                    expectedTile, normals[0], Point3D.Zero, 1f, 1, 1, 15, 0, isMirror: true);
                if (!testFace.IsMirror) throw new Exception("mirror-face tag");

                if (!ProgramSaveCompatibility()) throw new Exception("pre-mirror v29 stock migration classification");

                BlockRegistry.LoadFromFolder("Assets/Data/Minecraft");
                int classicMirrorId = BlockRegistry.GetId("mirror");
                if (!BlockRegistry.IsMinecraftMode || !BlockRegistry.IsMirror(classicMirrorId)
                    || !BlockRegistry.IsOpaque(classicMirrorId) || !BlockRegistry.IsSolid(classicMirrorId))
                    throw new Exception("Classic mirror catalog");

                Console.WriteLine("PASS mirror settings/mode/cap/material/faces/save-compat");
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
                    || Program.IsCompatiblePreMirrorStockCount(current - 2, current)) return false;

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
                return save.Chunks[0].Blocks[0] == current;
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
                var compiled = SpirvCompilation.CompileGlslToSpirv(fragmentSource, "main",
                    ShaderStages.Fragment, GlslCompileOptions.Default);
                if (compiled.SpirvBytes.Length == 0) throw new Exception("mirror fragment shader compilation");
            }
        }
    }
}
