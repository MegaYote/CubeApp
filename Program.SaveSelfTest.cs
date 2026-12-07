using System;
using System.Collections.Generic;
using System.IO;

namespace Cubuild
{
    public sealed partial class Program
    {
        /// <summary>Headless round-trip check for the v29 save payload. Run with
        /// <c>--save-selftest</c>; writes save_selftest_result.txt next to the exe.</summary>
        private static void RunSaveSelfTest()
        {
            string resultPath = Path.Combine(
                Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory,
                "save_selftest_result.txt");
            string dataDirectory = Path.Combine(Path.GetTempPath(),
                "cubuild-save-selftest-data-" + Guid.NewGuid().ToString("N"));
            string? previousDataDirectory = CustomBlockStore.DataDirectoryOverride;
            Directory.CreateDirectory(dataDirectory);
            CustomBlockStore.DataDirectoryOverride = dataDirectory;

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
                int wornPick = ItemRegistry.GetId("flint_pickaxe");
                RunToolDurabilityInventoryChecks(wornPick);
                RunInventoryClickChecks(wornPick);
                RunSmelterStationChecks();
                RunGravityRestoreChecks();
                save.Hotbar[2] = wornPick;
                save.HotbarCounts[2] = 1;
                save.HotbarDamage[2] = 17;
                save.Bag[7] = new InventorySlot { ItemId = wornPick, Count = 1, Damage = 23 };
                save.HasHeldStack = true;
                save.HeldItemId = wornPick;
                save.HeldCount = 1;
                save.HeldDamage = 31;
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
                save.DroppedItems.Add(new SavedDroppedItem
                {
                    ItemId = wornPick, Count = 1, Damage = 29,
                    X = 4.0, Y = 5.0, Z = 6.0, RotW = 1f,
                });
                save.SmelterStations.Add(new SavedSmelterStation
                {
                    X = 12, Y = 63, Z = -7,
                    StationBlockId = BlockRegistry.GetId("kiln"),
                    InputItemId = ItemRegistry.GetId("redclay"), InputCount = 5,
                    FuelItemId = ItemRegistry.GetId("planks"), FuelCount = 2,
                    OutputItemId = ItemRegistry.GetId("bricks"), OutputCount = 3,
                    ActiveFuelId = ItemRegistry.GetId("planks"), BurnTime = 0.75f, Progress = 0.4f,
                });
                save.SmelterStations.Add(new SavedSmelterStation
                {
                    X = -32, Y = 70, Z = 48,
                    StationBlockId = BlockRegistry.GetId("forge"),
                    InputItemId = ItemRegistry.GetId("raw_iron"), InputCount = 1,
                    FuelItemId = ItemRegistry.GetId("coal"), FuelCount = 4,
                    ActiveFuelId = ItemRegistry.GetId("coal"), BurnTime = 6.25f, Progress = 0.9f,
                });
                save.FallingBlocks.Add(new SavedFallingBlock
                {
                    BlockId = BlockRegistry.GetId("sand"), Meta = 7,
                    X = -4, Y = 87.375, Z = 12, Velocity = 11.5f,
                    SourceX = -4, SourceY = 91, SourceZ = 12,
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
                    CargoSlots = CreateCargoFixture(wornPick),
                    HasVehicleState = true, VehicleSpeed = -1.5f,
                    VehicleVelocityX = 0.01, VehicleVelocityY = -0.5, VehicleVelocityZ = 0.02,
                    VehicleFacing = 2,
                });
                var steveInventory = new InventorySlot[SteveMob.InventorySlotCount];
                steveInventory[3] = new InventorySlot { ItemId = wornPick, Count = 1, Damage = 41 };
                save.Mobs.Add(new SavedMob
                {
                    Type = "steve", X = 4, Y = 2, Z = 3, Yaw = 0,
                    CargoSlots = Array.Empty<InventorySlot>(),
                    SteveInventory = steveInventory,
                    StevePlannerStatePresent = true,
                });

                string path = Path.Combine(dataDirectory, "save.cubuild");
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
                if (loaded.SmelterStations.Count != save.SmelterStations.Count) throw new Exception("smelter station count");
                if (loaded.FallingBlocks.Count != save.FallingBlocks.Count) throw new Exception("falling block count");
                for (int i = 0; i < save.SmelterStations.Count; i++)
                {
                    var expected = save.SmelterStations[i];
                    var actual = loaded.SmelterStations[i];
                    if (actual.X != expected.X || actual.Y != expected.Y || actual.Z != expected.Z
                        || actual.StationBlockId != expected.StationBlockId
                        || actual.InputItemId != expected.InputItemId || actual.InputCount != expected.InputCount
                        || actual.FuelItemId != expected.FuelItemId || actual.FuelCount != expected.FuelCount
                        || actual.OutputItemId != expected.OutputItemId || actual.OutputCount != expected.OutputCount
                        || actual.ActiveFuelId != expected.ActiveFuelId || actual.BurnTime != expected.BurnTime
                        || actual.Progress != expected.Progress)
                        throw new Exception("smelter station state " + i);
                }
                for (int i = 0; i < save.FallingBlocks.Count; i++)
                {
                    var expected = save.FallingBlocks[i];
                    var actual = loaded.FallingBlocks[i];
                    if (actual.BlockId != expected.BlockId || actual.Meta != expected.Meta
                        || actual.X != expected.X || actual.Y != expected.Y || actual.Z != expected.Z
                        || actual.Velocity != expected.Velocity
                        || actual.SourceX != expected.SourceX || actual.SourceY != expected.SourceY
                        || actual.SourceZ != expected.SourceZ)
                        throw new Exception("falling block state " + i);
                }
                if (loaded.DroppedItems[0].ItemId != save.DroppedItems[0].ItemId) throw new Exception("drop item");
                if (loaded.DroppedItems[0].Age != save.DroppedItems[0].Age) throw new Exception("drop age");
                if (loaded.DroppedItems[1].Damage != 29) throw new Exception("dropped tool durability");
                if (loaded.Mobs.Count != 4) throw new Exception("mob count");
                if (loaded.HotbarDamage[2] != 17 || loaded.Bag[7].Damage != 23
                    || loaded.HeldDamage != 31) throw new Exception("player tool durability");
                if (loaded.Mobs[2].CargoSlots[0].Damage != 37
                    || loaded.Mobs[3].SteveInventory[3].Damage != 41)
                    throw new Exception("mob inventory tool durability");
                for (int i = 0; i < 3; i++)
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
            finally
            {
                CustomBlockStore.DataDirectoryOverride = previousDataDirectory;
                try
                {
                    if (Directory.Exists(dataDirectory)) Directory.Delete(dataDirectory, true);
                }
                catch { }
            }
        }

        private static void RunGravityRestoreChecks()
        {
            using var world = new GameWorld(5678, "GravitySaveSelfTest", 0, 1);
            const int x = 3, y = 80, z = 3;
            world.Chunks.GetOrCreateChunkForWorldPosition(x, y, z);
            int sandId = BlockRegistry.GetId("sand");
            int stoneId = BlockRegistry.GetId("stone");
            if (!world.Chunks.TrySetBlockLoadedOnly(x, y - 1, z, stoneId, 0)
                || !world.Chunks.TrySetBlockLoadedOnly(x, y, z, BlockRegistry.AirId, 0))
                throw new Exception("gravity selftest chunk setup");

            var saved = new SavedFallingBlock
            {
                BlockId = sandId, Meta = 7,
                X = x, Y = y + 0.5, Z = z, Velocity = 0f,
                SourceX = x, SourceY = y + 1, SourceZ = z,
            };
            world.BlockTicks.Gravity.RestoreFallingBlocks(new[] { saved });
            var captured = world.BlockTicks.Gravity.CaptureFallingBlocks();
            if (captured.Count != 1 || captured[0].BlockId != sandId || captured[0].Meta != 7
                || captured[0].Y != saved.Y || captured[0].Velocity != saved.Velocity)
                throw new Exception("gravity restore/capture state");

            world.BlockTicks.Gravity.UpdateFalling(0.1f);
            if (!world.Chunks.TryGetLoadedBlockAndMeta(x, y, z, out int landedId, out byte landedMeta)
                || landedId != sandId || landedMeta != 7)
                throw new Exception("gravity restored block landing");
            if (world.BlockTicks.Gravity.CaptureFallingBlocks().Count != 0)
                throw new Exception("settled mesh-wait block included in save");

            world.BlockTicks.Gravity.UpdateFalling(0f);
            world.BlockTicks.Gravity.UpdateFalling(0.1f);
            if (world.BlockTicks.Gravity.FallingBlocks.Count != 0
                || !world.Chunks.TryGetLoadedBlockAndMeta(x, y, z, out landedId, out landedMeta)
                || landedId != sandId || landedMeta != 7)
                throw new Exception("gravity block landed more than once");
        }

        private static InventorySlot[] CreateCargoFixture(int toolId)
        {
            var slots = new InventorySlot[OreCartEntity.CargoSlotCount];
            slots[0] = new InventorySlot { ItemId = toolId, Count = 1, Damage = 37 };
            return slots;
        }

        private static void RunSmelterStationChecks()
        {
            int forgeId = BlockRegistry.GetId("forge");
            int kilnId = BlockRegistry.GetId("kiln");
            int rawIronId = ItemRegistry.GetId("raw_iron");
            int ironId = ItemRegistry.GetId("iron");
            int redClayId = ItemRegistry.GetId("redclay");
            int bricksId = ItemRegistry.GetId("bricks");
            int coalId = ItemRegistry.GetId("coal");
            if (forgeId <= 0 || kilnId <= 0 || rawIronId <= 0 || ironId <= 0
                || redClayId <= 0 || bricksId <= 0 || coalId <= 0)
                throw new Exception("smelter selftest content IDs");

            RunFreightCargoCapacityChecks(rawIronId);

            using var world = new GameWorld(2468, "SmelterSelfTest", 1, 1) { Mode = GameMode.Survival };
            const int x = 3, y = 80, z = 3;
            if (!world.Chunks.TrySetBlock(x, y, z, forgeId)
                || !world.Chunks.TrySetBlock(x + 1, y, z, kilnId))
                throw new Exception("smelter selftest station placement");

            world.OpenSmelter(forgeId, x, y, z);
            world.HeldStack = (rawIronId, 1);
            world.SmeltClickSlot(0, rightClick: false);
            world.HeldStack = (coalId, 1);
            world.SmeltClickSlot(1, rightClick: false);
            world.CloseSmelter();

            world.OpenSmelter(kilnId, x + 1, y, z);
            world.HeldStack = (redClayId, 1);
            world.SmeltClickSlot(0, rightClick: false);
            world.HeldStack = (coalId, 1);
            world.SmeltClickSlot(1, rightClick: false);
            world.CloseSmelter();

            // Neither screen is open: both loaded stations must cook independently.
            world.TickSmelter(10f);
            world.OpenSmelter(forgeId, x, y, z);
            if (world.SmeltInput.HasValue || world.SmeltOutput is not { ItemId: var forgeOutput } || forgeOutput != ironId)
                throw new Exception("closed forge processing / state isolation");
            world.CloseSmelter();
            world.OpenSmelter(kilnId, x + 1, y, z);
            if (world.SmeltInput.HasValue || world.SmeltOutput is not { ItemId: var kilnOutput } || kilnOutput != bricksId)
                throw new Exception("closed kiln processing / state isolation");
            world.CloseSmelter();

            if (!world.TryBreakBlockAt(x, y, z, out _, damageTool: false))
                throw new Exception("smelter selftest break");
            var drops = world.CaptureDroppedItems();
            int recoveredIron = 0;
            foreach (var drop in drops) if (drop.ItemId == ironId) recoveredIron += drop.Count;
            if (recoveredIron != 1) throw new Exception("smelter contents recovery");
            world.TickSmelter(1f);
            drops = world.CaptureDroppedItems();
            recoveredIron = 0;
            foreach (var drop in drops) if (drop.ItemId == ironId) recoveredIron += drop.Count;
            if (recoveredIron != 1) throw new Exception("smelter contents recovered more than once");
            world.OpenSmelter(kilnId, x + 1, y, z);
            if (world.SmeltOutput is not { ItemId: var remainingOutput } || remainingOutput != bricksId)
                throw new Exception("breaking one station changed another");
            world.CloseSmelter();
        }

        private static void RunFreightCargoCapacityChecks(int itemId)
        {
            var cart = new OreCartEntity(Point3D.Zero, 0f);
            int stackCap = Math.Min(GameWorld.MaxStackSize, ItemRegistry.StackSizeOf(itemId));
            int cargoCapacity = stackCap * OreCartEntity.CargoSlotCount;
            int stored = cart.StoreCargo(itemId, cargoCapacity + 3);
            if (stored != cargoCapacity)
                throw new Exception("freight cargo stack/slot capacity");

            int total = 0;
            foreach (var slot in cart.CargoSlots)
            {
                if (slot.ItemId != itemId || slot.Count <= 0 || slot.Count > stackCap)
                    throw new Exception("freight cargo stack compatibility");
                total += slot.Count;
            }
            if (total != stored || cart.StoreCargo(itemId, 1) != 0)
                throw new Exception("freight cargo over-capacity conservation");

            int transferred = cart.TakeCargo(0, itemId, Math.Min(7, stackCap));
            if (transferred <= 0 || cart.StoreCargo(itemId, transferred) != transferred)
                throw new Exception("freight cargo round-trip transfer");
            total = 0;
            foreach (var slot in cart.CargoSlots) total += slot.Count;
            if (total != stored)
                throw new Exception("freight cargo transfer conservation");
        }

        private static void RunToolDurabilityInventoryChecks(int toolId)
        {
            using var world = new GameWorld(9876, "DurabilitySelfTest", 1, 1) { Mode = GameMode.Survival };
            for (int i = 0; i < GameWorld.HotbarSlots; i++)
            {
                world.Hotbar[i] = BlockRegistry.AirId;
                world.HotbarCounts[i] = 0;
                world.HotbarDamage[i] = 0;
            }
            var bag = new InventorySlot[40];
            bag[0] = new InventorySlot { ItemId = toolId, Count = 1, Damage = 17 };
            world.RestoreBag(bag);
            world.QuickMoveSlot(0);
            if (world.Hotbar[0] != toolId || world.HotbarDamage[0] != 17 || !world.BagSlots[0].IsEmpty)
                throw new Exception("quick-move durability");
            world.QuickMoveSlot(40);
            if (world.BagSlots[0].Damage != 17 || world.Hotbar[0] != BlockRegistry.AirId)
                throw new Exception("reverse quick-move durability");
            world.CursorClickSlot(0, rightClick: false);
            if (world.HeldStack?.ItemId != toolId || world.HeldDurability != 17)
                throw new Exception("cursor pickup durability");
            world.CursorClickSlot(40, rightClick: false);
            if (world.HotbarDamage[0] != 17 || world.HeldStack.HasValue)
                throw new Exception("cursor placement durability");

            world.SelectedSlot = 0;
            world.SelectedBlock = toolId;
            world.DamageSelectedTool(0);
            if (world.HotbarDamage[0] != 18) throw new Exception("successful-use damage");
            world.Mode = GameMode.Creative;
            world.DamageSelectedTool(0, allowNonMiningDurability: true);
            if (world.HotbarDamage[0] != 18) throw new Exception("creative durability immunity");
            world.Mode = GameMode.Survival;
            world.HotbarDamage[0] = ItemRegistry.DurabilityOf(toolId) - 1;
            if (!world.DamageSelectedTool(0) || world.Hotbar[0] != BlockRegistry.AirId
                || world.HotbarCounts[0] != 0 || world.HotbarDamage[0] != 0)
                throw new Exception("tool break cleanup");

            world.SpawnItemDrop(toolId, 1, new Point3D(0, 0, 0), toolDamage: 29);
            var drops = world.CaptureDroppedItems();
            if (drops.Count != 1 || drops[0].Damage != 29) throw new Exception("tool drop damage capture");
            world.RestoreDroppedItems(drops);
            if (world.CaptureDroppedItems()[0].Damage != 29) throw new Exception("tool drop damage restore");
        }

        private static void RunInventoryClickChecks(int toolId)
        {
            int stickId = ItemRegistry.GetId("stick");
            int rawIronId = ItemRegistry.GetId("raw_iron");
            if (stickId <= 0 || rawIronId <= 0 || ItemRegistry.WeightOf(rawIronId) <= 0)
                throw new Exception("inventory click selftest content IDs");

            using var world = new GameWorld(6543, "InventoryClickSelfTest", 1, 1) { Mode = GameMode.Survival };
            for (int i = 0; i < GameWorld.HotbarSlots; i++)
            {
                world.Hotbar[i] = BlockRegistry.AirId;
                world.HotbarCounts[i] = 0;
                world.HotbarDamage[i] = 0;
            }

            var bag = new InventorySlot[40];
            bag[0] = new InventorySlot { ItemId = stickId, Count = 10 };
            bag[1] = new InventorySlot { ItemId = stickId, Count = 1 };
            bag[2] = new InventorySlot { ItemId = toolId, Count = 1, Damage = 17 };
            world.RestoreBag(bag);

            // Right-click must pick up the last item too, and place exactly one on an empty slot.
            world.CursorClickSlot(1, rightClick: true);
            if (world.HeldStack != (stickId, 1) || !world.BagSlots[1].IsEmpty)
                throw new Exception("right-click single-item pickup");
            world.CursorClickSlot(40, rightClick: true);
            if (world.HeldStack.HasValue || world.Hotbar[0] != stickId || world.HotbarCounts[0] != 1)
                throw new Exception("right-click single-item placement");

            // A right-click pickup of an unstackable tool preserves its individual wear value.
            world.CursorClickSlot(2, rightClick: true);
            if (world.HeldStack != (toolId, 1) || world.HeldDurability != 17 || !world.BagSlots[2].IsEmpty)
                throw new Exception("right-click tool pickup durability");
            world.CursorClickSlot(41, rightClick: true);
            if (world.HeldStack.HasValue || world.Hotbar[1] != toolId || world.HotbarDamage[1] != 17)
                throw new Exception("right-click tool placement durability");

            // Right-click takes the rounded-up half; a second right-click places one, while a
            // left-click places the remainder as one stack.
            world.CursorClickSlot(0, rightClick: true);
            if (world.HeldStack != (stickId, 5) || world.BagSlots[0].Count != 5)
                throw new Exception("right-click half-stack pickup");
            world.CursorClickSlot(42, rightClick: true);
            if (world.HeldStack != (stickId, 4) || world.HotbarCounts[2] != 1)
                throw new Exception("right-click one-item placement");
            world.CursorClickSlot(43, rightClick: false);
            if (world.HeldStack.HasValue || world.HotbarCounts[3] != 4)
                throw new Exception("left-click stack placement");

            // Quick move stacks into partial matching slots and then empty slots without loss.
            for (int i = 0; i < GameWorld.HotbarSlots; i++)
            {
                world.Hotbar[i] = BlockRegistry.AirId;
                world.HotbarCounts[i] = 0;
                world.HotbarDamage[i] = 0;
            }
            bag = new InventorySlot[40];
            bag[0] = new InventorySlot { ItemId = stickId, Count = 10 };
            world.RestoreBag(bag);
            world.Hotbar[0] = stickId;
            world.HotbarCounts[0] = 60;
            world.QuickMoveSlot(0);
            if (!world.BagSlots[0].IsEmpty || world.HotbarCounts[0] != 64
                || world.Hotbar[1] != stickId || world.HotbarCounts[1] != 6)
                throw new Exception("quick-move partial stack transfer");
            world.QuickMoveSlot(41);
            if (world.BagSlots[0].ItemId != stickId || world.BagSlots[0].Count != 6
                || !world.BagSlots[1].IsEmpty || world.Hotbar[1] != BlockRegistry.AirId)
                throw new Exception("quick-move reverse transfer");

            // Crafting cells use the same one-item split rule as the bag.
            world.HeldStack = null;
            world.CraftingGrid[0] = (stickId, 1);
            world.CraftingClickSlot(0, rightClick: true);
            if (world.HeldStack != (stickId, 1) || world.CraftingGrid[0].ItemId != 0)
                throw new Exception("right-click single crafting ingredient pickup");
            if (world.TryCraft() || world.CraftingStatus != "No matching recipe.")
                throw new Exception("crafting refusal feedback");
            world.HeldStack = (toolId, 1);
            world.HeldDurability = 17;
            world.CraftingClickSlot(0, rightClick: false);
            if (world.CraftingStatus != "Tools cannot be placed in the crafting grid."
                || world.HeldStack?.ItemId != toolId || world.HeldDurability != 17)
                throw new Exception("crafting tool refusal feedback");
            world.CraftingGrid[1] = (stickId, 2);
            world.RefundCraftingGrid();
            if (world.CraftingGrid[1].ItemId != 0 || world.BagSlots[0].Count != 8)
                throw new Exception("crafting grid close refund");

            // The GUI dispatch wrapper also applies that rule to one-item cargo stacks.
            var cart = new OreCartEntity(Point3D.Zero, 0f);
            if (cart.StoreCargo(rawIronId, 1) != 1) throw new Exception("single cargo fixture");
            world.HeldStack = null;
            world.OreCartCursorClickSlot(cart, 0, rightClick: true);
            if (world.HeldStack != (rawIronId, 1) || !cart.CargoSlots[0].IsEmpty)
                throw new Exception("right-click single cargo pickup");
            world.OreCartCursorClickSlot(cart, 0, rightClick: false);
            if (world.HeldStack.HasValue || cart.CargoSlots[0].ItemId != rawIronId
                || cart.CargoSlots[0].Count != 1)
                throw new Exception("cargo cursor transfer conservation");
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
