using System;
using System.Collections.Generic;
using System.IO;

namespace Cubuild
{
    public sealed partial class Program
    {
        /// <summary>Headless round-trip check for the v26 save payload. Run with
        /// <c>--save-selftest</c>; writes save_selftest_result.txt next to the exe.</summary>
        private static void RunSaveSelfTest()
        {
            string resultPath = Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                "save_selftest_result.txt");

            try
            {
                BlockRegistry.LoadDefault();
                ItemRegistry.LoadDefault();
                CustomBlockStore.Load();
                BlockRegistry.AppendCustomBlocks(CustomBlockStore.Records);
                RecipeRegistry.LoadDefault();

                var save = new WorldSave
                {
                    Name = "SaveSelfTest",
                    Seed = 12345,
                    GenVersion = GameWorld.GenerationVersion,
                    PlayerX = 12.5,
                    PlayerY = 64.0,
                    PlayerZ = -7.25,
                    PlayerHealth = 9,
                    WorldTime = 123456,
                };
                save.CaptureCurrentCustomPalette();
                save.TerritoryTotalSeconds = 987.5;
                save.TerritoryEstablished = true;
                save.TerritoryCenterX = 4;
                save.TerritoryCenterZ = -3;
                save.TerritoryTime.Add(new SavedChunkTime(4, -3, 600.0));
                save.TerritoryTime.Add(new SavedChunkTime(5, -3, 300.0));
                save.AttentionNow = 500.0;
                save.AttentionEntries.Add(new SavedAttentionEntry(4, -3, 42.5, 450.0));
                save.PointsOfInterest.Add(new PointOfInterest(PoiKind.Kiln, 10, 20, 30));
                save.PointsOfInterest.Add(new PointOfInterest(PoiKind.Torch, 11, 21, 31));
                save.SchedulerTick = 777;
                save.SchedulerPending.Add(new SavedSchedulerTick(1, 2, 3, 780));
                save.DroppedItems.Add(new SavedDroppedItem
                {
                    ItemId = ItemRegistry.GetId("stick"),
                    Count = 3,
                    X = 1.0, Y = 2.0, Z = 3.0,
                    Age = 12.5f,
                    RotW = 1f,
                    SpinSpeed = 2.0f,
                    FlyTime = 0.25f,
                });
                save.Mobs.Add(new SavedMob
                {
                    Type = "cart", X = 1, Y = 2, Z = 3, Yaw = 0.5f,
                    CargoSlots = Array.Empty<InventorySlot>(),
                    HasVehicleState = true, VehicleSpeed = 4.25f,
                    VehicleVelocityX = 0.125, VehicleVelocityY = -0.25, VehicleVelocityZ = 0.5,
                    VehicleFacing = 1, VehicleLeaderIndex = 1,
                });
                save.Mobs.Add(new SavedMob
                {
                    Type = "locomotivehot", X = 2, Y = 2, Z = 3, Yaw = 0.5f,
                    CargoSlots = Array.Empty<InventorySlot>(),
                    HasVehicleState = true, VehicleSpeed = 12.5f,
                    VehicleVelocityX = -0.75, VehicleVelocityY = 0, VehicleVelocityZ = 0.25,
                    VehicleFacing = 3, VehicleFollowerIndex = 0,
                });
                save.Mobs.Add(new SavedMob
                {
                    Type = "orecart", X = 3, Y = 2, Z = 3, Yaw = 0,
                    HasVehicleState = true, VehicleSpeed = -1.5f,
                    VehicleVelocityX = 0.01, VehicleVelocityY = -0.5, VehicleVelocityZ = 0.02,
                    VehicleFacing = 2,
                });

                string path = Path.Combine(Path.GetTempPath(), "cubuild_save_selftest.cubuild");
                save.Save(path);
                var loaded = WorldSave.Load(path);
                if (loaded == null)
                    throw new InvalidOperationException("WorldSave.Load returned null.");

                if (loaded.FileVersion != WorldSave.Version) throw new Exception("version");
                if (loaded.TerritoryTotalSeconds != save.TerritoryTotalSeconds) throw new Exception("territory total");
                if (loaded.TerritoryEstablished != save.TerritoryEstablished) throw new Exception("territory flag");
                if (loaded.TerritoryCenterX != save.TerritoryCenterX) throw new Exception("territory center x");
                if (loaded.TerritoryCenterZ != save.TerritoryCenterZ) throw new Exception("territory center z");
                if (loaded.TerritoryTime.Count != save.TerritoryTime.Count) throw new Exception("territory count");
                if (loaded.AttentionEntries.Count != save.AttentionEntries.Count) throw new Exception("attention count");
                if (loaded.PointsOfInterest.Count != save.PointsOfInterest.Count) throw new Exception("poi count");
                if (loaded.SchedulerPending.Count != save.SchedulerPending.Count) throw new Exception("scheduler count");
                if (loaded.DroppedItems.Count != save.DroppedItems.Count) throw new Exception("drop count");
                if (loaded.DroppedItems[0].ItemId != save.DroppedItems[0].ItemId) throw new Exception("drop item");
                if (loaded.DroppedItems[0].Age != save.DroppedItems[0].Age) throw new Exception("drop age");
                if (loaded.Mobs.Count != 3) throw new Exception("vehicle count");
                for (int i = 0; i < save.Mobs.Count; i++)
                {
                    var expected = save.Mobs[i];
                    var actual = loaded.Mobs[i];
                    if (!actual.HasVehicleState || actual.Type != expected.Type
                        || actual.VehicleSpeed != expected.VehicleSpeed
                        || actual.VehicleVelocityX != expected.VehicleVelocityX
                        || actual.VehicleVelocityY != expected.VehicleVelocityY
                        || actual.VehicleVelocityZ != expected.VehicleVelocityZ
                        || actual.VehicleFacing != expected.VehicleFacing
                        || actual.VehicleLeaderIndex != expected.VehicleLeaderIndex
                        || actual.VehicleFollowerIndex != expected.VehicleFollowerIndex)
                        throw new Exception("vehicle state " + i);
                }
                if (!SaveSnapshotMatches(save, loaded)) throw new Exception("staged snapshot comparison");

                File.WriteAllText(resultPath, "PASS " + WorldSave.Version + "\n" + path);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(resultPath, "FAIL\n" + ex); } catch { }
            }
        }

        private static void RunSaveLoadTest(string savePath)
        {
            string resultPath = Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                "save_loadtest_result.txt");
            try
            {
                BlockRegistry.LoadDefault();
                ItemRegistry.LoadDefault();
                CustomBlockStore.Load();
                BlockRegistry.AppendCustomBlocks(CustomBlockStore.Records);
                RecipeRegistry.LoadDefault();

                var loaded = WorldSave.Load(savePath);
                if (loaded == null) throw new InvalidOperationException("WorldSave.Load returned null.");
                File.WriteAllText(resultPath,
                    $"PASS v{loaded.FileVersion} chunks={loaded.Chunks.Count} mobs={loaded.Mobs.Count}");
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(resultPath, "FAIL\n" + ex); } catch { }
            }
        }
    }
}
