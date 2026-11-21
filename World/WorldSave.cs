using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Cubuild
{
    public sealed class SavedChunk
    {
        public int Layer;
        public int X, Z;
        public int SectionY;
        /// <summary>v13: true when this record contains sparse final-cell patches instead of
        /// full arrays. Older saves always load as full snapshots.</summary>
        public bool IsDelta;
        public SavedChunkDeltaCell[] DeltaCells = Array.Empty<SavedChunkDeltaCell>();
        public byte[] Blocks = Array.Empty<byte>();
        public byte[] Meta = Array.Empty<byte>();
    }

    public sealed class SavedMob
    {
        public string Type = "";
        public double X, Y, Z;
        public float Yaw;
        public int Health = 10;
        /// <summary>Rare brute variant (1 in 50 zombies): 2x size, half speed, double health.</summary>
        public bool Brute;
        /// <summary>Successful melee hits received by a vehicle before this save.</summary>
        public int VehicleMeleeHitCount;
        /// <summary>v26 trailing extension: saved rail-vehicle motion. Non-vehicles leave this false.</summary>
        public bool HasVehicleState;
        public float VehicleSpeed;
        public double VehicleVelocityX, VehicleVelocityY, VehicleVelocityZ;
        public int VehicleFacing = -1;
        /// <summary>Stable indices into WorldSave.Mobs; -1 means no coupling.</summary>
        public int VehicleLeaderIndex = -1, VehicleFollowerIndex = -1;
        /// <summary>v10: ore-cart-only cargo payload; other mob types leave this empty.</summary>
        public InventorySlot[] CargoSlots = new InventorySlot[OreCartEntity.CargoSlotCount];
        /// <summary>v16: Steve-only personal materials and resumable shelter plan.</summary>
        public InventorySlot[] SteveInventory = Array.Empty<InventorySlot>();
        public int SteveBlueprintIndex = -1;
        public int SteveAnchorX, SteveAnchorY, SteveAnchorZ;
        public int SteveRotation;
        public long StevePlacedMask;
        /// <summary>v18: exact hidden procedural construction geometry and generator identity.</summary>
        public int StevePlanSize;
        public int StevePlanMaterialItemId;
        public int StevePlanGeneratorVersion;
        public int[] StevePlanCells = Array.Empty<int>();
        /// <summary>v17: persistent selected project and weighted planner/exploration state.</summary>
        public bool SteveHasSite;
        public int SteveProjectSeed;
        public int SteveMaterialItemId;
        public int SteveRequiredMaterialCount;
        public int StevePlannerGoal;
        public int StevePlannerChoiceCount;
        public int StevePlannerFailureCount;
        public int StevePlannerFailureCooldownTicks;
        public int StevePlannerLastFailedGoal;
        public bool SteveHasExplorationTarget;
        public bool SteveExplorationHold;
        public int SteveExplorationTargetX, SteveExplorationTargetY, SteveExplorationTargetZ;
        public int SteveExplorationOriginX, SteveExplorationOriginZ;
        public int SteveExplorationRing, SteveExplorationSector;
        /// <summary>Runtime marker distinguishing v17+ state from v1-v16 defaults.</summary>
        public bool StevePlannerStatePresent;
        /// <summary>v19: last verified stand inside Steve's completed shelter.</summary>
        public bool SteveHasHomeRefuge;
        public int SteveHomeRefugeX, SteveHomeRefugeY, SteveHomeRefugeZ;
    }

    /// <summary>World-time burnout schedule for one sap torch (v11).</summary>
    public sealed class SavedSapTorchTimer
    {
        public int X, Y, Z;
        public long GraceEndTick;
        /// <summary>Zero until the grace period elapses and the randomized lifetime is chosen.</summary>
        public long BurnAtTick;
    }

    /// <summary>Absolute world-time detonation deadline for one placed bomb (v14).</summary>
    public sealed class SavedBombFuse
    {
        public int X, Y, Z;
        public long DueWorldTime;
    }

    /// <summary>Authoritative in-flight bomb state (v15).</summary>
    public sealed class SavedBombProjectile
    {
        public long Id;
        public double X, Y, Z;
        public double VelocityX, VelocityY, VelocityZ;
        public long DueWorldTime;
    }

    /// <summary>v25: one chunk's accumulated player time (territory tracker).</summary>
    public readonly record struct SavedChunkTime(int X, int Z, double Seconds);

    /// <summary>v25: one chunk's attention heat and its last-update timestamp.</summary>
    public readonly record struct SavedAttentionEntry(int X, int Z, double Score, double LastUpdate);

    /// <summary>v25: one pending scheduled block tick.</summary>
    public readonly record struct SavedSchedulerTick(int X, int Y, int Z, int DueTick);

    /// <summary>v25: one ordinary ground drop.</summary>
    public sealed class SavedDroppedItem
    {
        public int ItemId, Count, Damage;
        public double X, Y, Z;
        public double VelocityX, VelocityY, VelocityZ;
        public float Age;
        public float RotX, RotY, RotZ, RotW;
        public float SpinAxisX, SpinAxisY, SpinAxisZ, SpinSpeed;
        public float FlyTime;
    }

    /// <summary>v28: persistent contents and processing state for one placed kiln or forge.</summary>
    public sealed class SavedSmelterStation
    {
        public int X, Y, Z;
        public int StationBlockId;
        public int InputItemId, InputCount;
        public int FuelItemId, FuelCount;
        public int OutputItemId, OutputCount;
        public int ActiveFuelId;
        public float BurnTime, Progress;
    }

    /// <summary>v29: one moving gravity block. Settled blocks waiting for a mesh are already
    /// present in the saved chunk and are not represented here.</summary>
    public sealed class SavedFallingBlock
    {
        public int BlockId;
        public byte Meta;
        public double X, Y, Z;
        public float Velocity;
        public int SourceX, SourceY, SourceZ;
    }

    /// <summary>
    /// One world save: header (name/seed), player state, modified chunks (full arrays or v13
    /// sparse deltas), and mob state. Serialized to a Deflate-compressed .cubuild file.
    /// </summary>
    public sealed class WorldSave
    {
        public const string Magic = "CUBW";
        public const int Version = 29;
        /// <summary>Binary version read from disk; new/in-memory saves use the current version.</summary>
        public int FileVersion = Version;
        /// <summary>v24 custom-content manifest version (v21-v23 used 1, 2, or 3).</summary>
        public int CustomContentVersion = CustomBlockStore.SaveManifestVersion;
        /// <summary>v24: stock block count the saved numeric IDs were written against.</summary>
        public int CustomBaseStockCount;
        /// <summary>v21-v23 manifest fields; retained for reading historical saves.</summary>
        public int CustomBlockCount;
        public string CustomBlockSignature = "";
        public string CustomBlockIdentitySignature = "";
        /// <summary>v24: complete ordered embedded palette, including immutable UID and content hash.</summary>
        public List<CustomBlockRecord> CustomBlocks = new();
        /// <summary>Ordered UID + content-hash signature for staged-save verification.</summary>
        public string CustomPaletteSignature => CustomBlockStore.PaletteSignatureForRecords(CustomBlocks, CustomBlocks.Count);

        // ---- v25 internal world memory -------------------------------------------------
        public double TerritoryTotalSeconds;
        public bool TerritoryEstablished;
        public int TerritoryCenterX, TerritoryCenterZ;
        public List<SavedChunkTime> TerritoryTime = new();
        public double AttentionNow;
        public List<SavedAttentionEntry> AttentionEntries = new();
        public List<PointOfInterest> PointsOfInterest = new();
        public int SchedulerTick;
        public List<SavedSchedulerTick> SchedulerPending = new();
        public List<SavedDroppedItem> DroppedItems = new();
        /// <summary>v28 trailing extension: persistent kiln/forge station state.</summary>
        public List<SavedSmelterStation> SmelterStations = new();
        /// <summary>v29 trailing extension: blocks currently removed from the grid and falling.</summary>
        public List<SavedFallingBlock> FallingBlocks = new();

        private const int SmelterExtensionMagic = 0x31544D53; // "SMT1"
        private const int SmelterExtensionVersion = 1;
        private const int FallingExtensionMagic = 0x314C4146; // "FAL1"
        private const int FallingExtensionVersion = 1;

        public string Name = "World 1";
        /// <summary>Runtime-only save-file key (the path may differ from Name after a rename).</summary>
        public string SourceFileName = "";
        public int Seed;
        /// <summary>
        /// Terrain-generation version this world was originally made with (stamped at creation).
        /// 0 = made before versioning existed. When this differs from the current build's
        /// generation version, unexplored terrain may regenerate differently - the game shows a
        /// warning instead of mutating silently. Never upgraded on save so a world keeps its
        /// true age.
        /// </summary>
        public int GenVersion;
        /// <summary>GameMode int (0 = Creative, 1 = Survival). Older saves default to Creative.</summary>
        public int Mode = (int)GameMode.Creative;
        /// <summary>Classic pack fork: when true, load Minecraft-faithful blocks/items/recipes
    /// (shown as "Classic" in the menu); false is the default "Complex" pack.</summary>
        public bool IsMinecraftMode;
        /// <summary>v9: use the station-tiered Classic Survival recipe progression.</summary>
        public bool FrontierProgression;
        public double PlayerX, PlayerY, PlayerZ;
        public float Yaw, Pitch;
        public int SelectedSlot;
        public int[] Hotbar = new int[10];
        public int[] HotbarCounts = new int[10];
        /// <summary>v27 trailing extension: per-instance damage parallel to the hotbar.</summary>
        public int[] HotbarDamage = new int[10];
        /// <summary>v5: full E-menu bag (4 rows x 10), Minecraft-style inventory persistence.</summary>
        public InventorySlot[] Bag = new InventorySlot[40];
        /// <summary>v5: stack riding the cursor when the inventory closed.</summary>
        public bool HasHeldStack;
        public int HeldItemId;
        public int HeldCount;
        /// <summary>v27 trailing extension: damage on the cursor's single durable item.</summary>
        public int HeldDamage;
        /// <summary>v5: player hearts (0..10).</summary>
        public int PlayerHealth = 10;
        /// <summary>v5: day/night clock in world ticks (full cycle = 24000).</summary>
        public long WorldTime;
        public List<SavedChunk> Chunks = new();
        public List<SavedMob> Mobs = new();
        public List<SavedSapTorchTimer> SapTorchTimers = new();
        /// <summary>v14: absolute world-time fuse deadlines; old bomb blocks have no fuse entry.</summary>
        public List<SavedBombFuse> BombFuses = new();
        /// <summary>v15: active launched bombs, including their absolute fuse deadlines.</summary>
        public List<SavedBombProjectile> BombProjectiles = new();
        /// <summary>v12: neighboring world-save keys for the four horizontal boundaries.</summary>
        public string LinkedPositiveXWorld = "";
        public string LinkedNegativeXWorld = "";
        public string LinkedPositiveZWorld = "";
        public string LinkedNegativeZWorld = "";

        /// <summary>Attaches the currently installed custom palette to this snapshot. Used when a
        /// save captured by an older format is rewritten (for example a boundary-link repair).</summary>
        public void CaptureCurrentCustomPalette()
        {
            CustomContentVersion = CustomBlockStore.SaveManifestVersion;
            CustomBaseStockCount = BlockRegistry.StockCount;
            CustomBlocks = CustomBlockStore.SnapshotRecords().ToList();
            CustomBlockCount = CustomBlocks.Count;
        }

        public void Save(string path)
        {
            // A WorldSave read from an older format has no embedded v24 palette. Its block/item
            // IDs have already been normalized to the installed catalog by ApplyWorldSave, so a
            // rewrite must embed the current installed palette rather than an empty/default one.
            if (FileVersion < Version) CaptureCurrentCustomPalette();
            // Stream through Deflate directly. Large full-array fallbacks should not require a
            // second, uncompressed copy of the entire world in memory.
            using var file = File.Create(path);
            using var deflate = new DeflateStream(file, CompressionLevel.Optimal);
            using (var w = new BinaryWriter(deflate, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(Magic);
                w.Write(Version);
                w.Write(Name);
                w.Write(Seed);
                w.Write(Mode);
                w.Write(PlayerX);
                w.Write(PlayerY);
                w.Write(PlayerZ);
                w.Write(Yaw);
                w.Write(Pitch);
                w.Write(SelectedSlot);
                for (int i = 0; i < 10; i++) w.Write(i < Hotbar.Length ? Hotbar[i] : 0);
                for (int i = 0; i < 10; i++) w.Write(i < HotbarCounts.Length ? HotbarCounts[i] : 0);

                // v5: full player + inventory state (bag, cursor, health, time of day).
                w.Write(PlayerHealth);
                w.Write(WorldTime);
                for (int i = 0; i < 40; i++)
                {
                    var slot = i < Bag.Length ? Bag[i] : default;
                    w.Write(slot.ItemId);
                    w.Write(slot.Count);
                }
                w.Write(HasHeldStack);
                w.Write(HeldItemId);
                w.Write(HeldCount);
                w.Write(GenVersion);
                w.Write(IsMinecraftMode);
                w.Write(FrontierProgression);

                w.Write(Chunks.Count);
                foreach (var c in Chunks)
                {
                    w.Write(c.Layer);
                    w.Write(c.X);
                    w.Write(c.Z);
                    w.Write(c.SectionY);
                    w.Write(c.IsDelta);
                    if (c.IsDelta)
                    {
                        w.Write(c.DeltaCells.Length);
                        foreach (var cell in c.DeltaCells)
                        {
                            w.Write(cell.Index); // Int32: sky chunks exceed 65,535 cells
                            w.Write(cell.Block);
                            w.Write(cell.Meta);
                        }
                    }
                    else
                    {
                        w.Write(c.Blocks.Length);
                        w.Write(c.Blocks);
                        w.Write(c.Meta.Length);
                        w.Write(c.Meta);
                    }
                }

                w.Write(Mobs.Count);
                foreach (var m in Mobs)
                {
                    w.Write(m.Type);
                    w.Write(m.X);
                    w.Write(m.Y);
                    w.Write(m.Z);
                    w.Write(m.Yaw);
                    w.Write(m.Health);
                    w.Write(m.Brute);
                    w.Write(m.VehicleMeleeHitCount);
                    if (m.Type == "orecart")
                    {
                        for (int i = 0; i < OreCartEntity.CargoSlotCount; i++)
                        {
                            var slot = i < m.CargoSlots.Length ? m.CargoSlots[i] : default;
                            w.Write(slot.ItemId);
                            w.Write(slot.Count);
                        }
                    }
                }

                // v11: absolute world-time schedule for each placed sap torch.
                w.Write(SapTorchTimers.Count);
                foreach (var timer in SapTorchTimers)
                {
                    w.Write(timer.X);
                    w.Write(timer.Y);
                    w.Write(timer.Z);
                    w.Write(timer.GraceEndTick);
                    w.Write(timer.BurnAtTick);
                }

                // v12: side-specific links are save-file keys, not display names. Older saves
                // end immediately after the sap-torch timers and load with empty links.
                w.Write(LinkedPositiveXWorld ?? "");
                w.Write(LinkedNegativeXWorld ?? "");
                w.Write(LinkedPositiveZWorld ?? "");
                w.Write(LinkedNegativeZWorld ?? "");
                w.Write(BombFuses.Count);
                foreach (var fuse in BombFuses)
                {
                    w.Write(fuse.X);
                    w.Write(fuse.Y);
                    w.Write(fuse.Z);
                    w.Write(fuse.DueWorldTime);
                }
                w.Write(BombProjectiles.Count);
                foreach (var projectile in BombProjectiles)
                {
                    w.Write(projectile.Id);
                    w.Write(projectile.X);
                    w.Write(projectile.Y);
                    w.Write(projectile.Z);
                    w.Write(projectile.VelocityX);
                    w.Write(projectile.VelocityY);
                    w.Write(projectile.VelocityZ);
                    w.Write(projectile.DueWorldTime);
                }
                // v16-v18: Steve's private inventory, construction project, weighted planner,
                // and exploration frontier. Keep the extension at the tail so v1-v15 stays readable.
                int steveCount = 0;
                for (int i = 0; i < Mobs.Count; i++)
                    if (string.Equals(Mobs[i].Type, "steve", StringComparison.Ordinal)) steveCount++;
                w.Write(steveCount);
                for (int i = 0; i < Mobs.Count; i++)
                {
                    var mob = Mobs[i];
                    if (!string.Equals(mob.Type, "steve", StringComparison.Ordinal)) continue;
                    w.Write(i);
                    for (int slotIndex = 0; slotIndex < SteveMob.InventorySlotCount; slotIndex++)
                    {
                        var slot = slotIndex < mob.SteveInventory.Length ? mob.SteveInventory[slotIndex] : default;
                        w.Write(slot.ItemId);
                        w.Write(slot.Count);
                    }
                    w.Write(mob.SteveBlueprintIndex);
                    w.Write(mob.SteveAnchorX);
                    w.Write(mob.SteveAnchorY);
                    w.Write(mob.SteveAnchorZ);
                    w.Write(mob.SteveRotation);
                    w.Write(mob.StevePlacedMask);
                    w.Write(mob.SteveHasSite);
                    w.Write(mob.SteveProjectSeed);
                    w.Write(mob.SteveMaterialItemId);
                    w.Write(mob.SteveRequiredMaterialCount);
                    w.Write(mob.StevePlannerGoal);
                    w.Write(mob.StevePlannerChoiceCount);
                    w.Write(mob.StevePlannerFailureCount);
                    w.Write(mob.StevePlannerFailureCooldownTicks);
                    w.Write(mob.StevePlannerLastFailedGoal);
                    w.Write(mob.SteveHasExplorationTarget);
                    w.Write(mob.SteveExplorationHold);
                    w.Write(mob.SteveExplorationTargetX);
                    w.Write(mob.SteveExplorationTargetY);
                    w.Write(mob.SteveExplorationTargetZ);
                    w.Write(mob.SteveExplorationOriginX);
                    w.Write(mob.SteveExplorationOriginZ);
                    w.Write(mob.SteveExplorationRing);
                    w.Write(mob.SteveExplorationSector);
                    w.Write(mob.StevePlanSize);
                    w.Write(mob.StevePlanMaterialItemId);
                    w.Write(mob.StevePlanGeneratorVersion);
                    int planCellCount = Math.Min(63, mob.StevePlanCells.Length / 3);
                    w.Write(planCellCount);
                    for (int cell = 0; cell < planCellCount; cell++)
                    {
                        w.Write(mob.StevePlanCells[cell * 3]);
                        w.Write(mob.StevePlanCells[cell * 3 + 1]);
                        w.Write(mob.StevePlanCells[cell * 3 + 2]);
                    }
                }
                // v19: append the refuge extension after every v18 Steve plan payload. This
                // leaves all historical layouts and the v16-v18 construction payload unchanged.
                w.Write(steveCount);
                for (int i = 0; i < Mobs.Count; i++)
                {
                    var mob = Mobs[i];
                    if (!string.Equals(mob.Type, "steve", StringComparison.Ordinal)) continue;
                    w.Write(i);
                    w.Write(mob.SteveHasHomeRefuge);
                    w.Write(mob.SteveHomeRefugeX);
                    w.Write(mob.SteveHomeRefugeY);
                    w.Write(mob.SteveHomeRefugeZ);
                }
                // v24 replaces the v21-v23 manifest with a fully embedded ordered palette.
                // The saved base stock count lets load reject incompatible stock packs before
                // any numeric block/item ID is remapped.
                w.Write(CustomBlockStore.SaveManifestVersion);
                w.Write(CustomBaseStockCount);
                w.Write(CustomBlocks.Count);
                foreach (var block in CustomBlocks)
                {
                    w.Write(block.Uid ?? "");
                    w.Write(block.ContentHash ?? "");
                    w.Write(block.Id ?? "");
                    w.Write(block.DisplayName ?? "");
                    for (int face = 0; face < CustomBlockStore.FaceCount; face++)
                    {
                        byte[] pixels = block.Faces[face];
                        w.Write(pixels.Length);
                        w.Write(pixels);
                    }
                    w.Write(block.Solid);
                    w.Write(block.Opaque.HasValue);
                    if (block.Opaque.HasValue) w.Write(block.Opaque.Value);
                    w.Write(block.Gravity);
                    w.Write(block.LightEmission);
                    w.Write(block.Inventory);
                    w.Write(block.Placeable);
                    w.Write(block.Hardness);
                    w.Write(block.MapColorOverride.HasValue);
                    if (block.MapColorOverride.HasValue) w.Write(block.MapColorOverride.Value);
                    var aliases = block.Aliases ?? new List<string>();
                    w.Write(aliases.Count);
                    foreach (var alias in aliases) w.Write(alias ?? "");
                }
                // Palette identity over the ordered embedded (UID, content hash) pairs. This is
                // verified on read and compared by staged-save semantic verification.
                w.Write(CustomPaletteSignature);
                // v25: internal world memory, scheduler, and ground drops.
                w.Write(TerritoryTotalSeconds);
                w.Write(TerritoryEstablished);
                w.Write(TerritoryCenterX);
                w.Write(TerritoryCenterZ);
                w.Write(TerritoryTime.Count);
                foreach (var t in TerritoryTime)
                {
                    w.Write(t.X);
                    w.Write(t.Z);
                    w.Write(t.Seconds);
                }
                w.Write(AttentionNow);
                w.Write(AttentionEntries.Count);
                foreach (var a in AttentionEntries)
                {
                    w.Write(a.X);
                    w.Write(a.Z);
                    w.Write(a.Score);
                    w.Write(a.LastUpdate);
                }
                w.Write(PointsOfInterest.Count);
                foreach (var poi in PointsOfInterest)
                {
                    w.Write((int)poi.Kind);
                    w.Write(poi.X);
                    w.Write(poi.Y);
                    w.Write(poi.Z);
                }
                w.Write(SchedulerTick);
                w.Write(SchedulerPending.Count);
                foreach (var t in SchedulerPending)
                {
                    w.Write(t.X);
                    w.Write(t.Y);
                    w.Write(t.Z);
                    w.Write(t.DueTick);
                }
                w.Write(DroppedItems.Count);
                foreach (var d in DroppedItems)
                {
                    w.Write(d.ItemId);
                    w.Write(d.Count);
                    w.Write(d.X);
                    w.Write(d.Y);
                    w.Write(d.Z);
                    w.Write(d.VelocityX);
                    w.Write(d.VelocityY);
                    w.Write(d.VelocityZ);
                    w.Write(d.Age);
                    w.Write(d.RotX);
                    w.Write(d.RotY);
                    w.Write(d.RotZ);
                    w.Write(d.RotW);
                    w.Write(d.SpinAxisX);
                    w.Write(d.SpinAxisY);
                    w.Write(d.SpinAxisZ);
                    w.Write(d.SpinSpeed);
                    w.Write(d.FlyTime);
                }
                // v26: rail vehicle motion and couplings, appended so all prior layouts remain
                // byte-for-byte readable. Mob-list indices are stable for this snapshot and avoid
                // relying on runtime object IDs or floating-point position matching.
                int vehicleCount = 0;
                for (int i = 0; i < Mobs.Count; i++)
                    if (Mobs[i].HasVehicleState && IsRailVehicleType(Mobs[i].Type)) vehicleCount++;
                w.Write(vehicleCount);
                for (int i = 0; i < Mobs.Count; i++)
                {
                    var mob = Mobs[i];
                    if (!mob.HasVehicleState || !IsRailVehicleType(mob.Type)) continue;
                    w.Write(i);
                    w.Write(mob.VehicleSpeed);
                    w.Write(mob.VehicleVelocityX);
                    w.Write(mob.VehicleVelocityY);
                    w.Write(mob.VehicleVelocityZ);
                    w.Write(mob.VehicleFacing);
                    w.Write(mob.VehicleLeaderIndex);
                    w.Write(mob.VehicleFollowerIndex);
                }
                // v27: per-instance tool damage. Appending this after every prior extension
                // keeps v1-v26 byte layouts unchanged and lets old saves default to pristine.
                for (int i = 0; i < 10; i++) w.Write(i < HotbarDamage.Length ? HotbarDamage[i] : 0);
                for (int i = 0; i < 40; i++) w.Write(i < Bag.Length ? Bag[i].Damage : 0);
                w.Write(HeldDamage);
                w.Write(Mobs.Count);
                for (int i = 0; i < Mobs.Count; i++)
                {
                    var mob = Mobs[i];
                    w.Write(i);
                    w.Write(mob.CargoSlots.Length);
                    foreach (var slot in mob.CargoSlots) w.Write(slot.Damage);
                    w.Write(mob.SteveInventory.Length);
                    foreach (var slot in mob.SteveInventory) w.Write(slot.Damage);
                }
                w.Write(DroppedItems.Count);
                foreach (var drop in DroppedItems) w.Write(drop.Damage);
                // v28 trailing extension. Keep v1-v27 layouts unchanged and identify the
                // extension independently so a malformed/unsupported station payload is rejected.
                w.Write(SmelterExtensionMagic);
                w.Write(SmelterExtensionVersion);
                w.Write(SmelterStations.Count);
                foreach (var station in SmelterStations)
                {
                    w.Write(station.X);
                    w.Write(station.Y);
                    w.Write(station.Z);
                    w.Write(station.StationBlockId);
                    w.Write(station.InputItemId);
                    w.Write(station.InputCount);
                    w.Write(station.FuelItemId);
                    w.Write(station.FuelCount);
                    w.Write(station.OutputItemId);
                    w.Write(station.OutputCount);
                    w.Write(station.ActiveFuelId);
                    w.Write(station.BurnTime);
                    w.Write(station.Progress);
                }
                // v29: preserve active falling entities after the v28 extension. Landed blocks
                // awaiting remesh are omitted because their cell is already in the chunk payload.
                w.Write(FallingExtensionMagic);
                w.Write(FallingExtensionVersion);
                w.Write(FallingBlocks.Count);
                foreach (var falling in FallingBlocks)
                {
                    w.Write(falling.BlockId);
                    w.Write(falling.Meta);
                    w.Write(falling.X);
                    w.Write(falling.Y);
                    w.Write(falling.Z);
                    w.Write(falling.Velocity);
                    w.Write(falling.SourceX);
                    w.Write(falling.SourceY);
                    w.Write(falling.SourceZ);
                }
                w.Flush();
            }
        }

        public static WorldSave? Load(string path)
        {
            try
            {
                using var file = File.OpenRead(path);
                using var inflate = new DeflateStream(file, CompressionMode.Decompress);
                using var reader = new BinaryReader(inflate, Encoding.UTF8);
                if (reader.ReadString() != Magic) return null;
                int version = reader.ReadInt32();
                if (version > Version) return null;

                var save = new WorldSave();
                save.FileVersion = version;
                save.SourceFileName = Path.GetFileNameWithoutExtension(path);
                save.Name = reader.ReadString();
                save.Seed = reader.ReadInt32();
                if (version >= 3) save.Mode = reader.ReadInt32();
                save.PlayerX = reader.ReadDouble();
                save.PlayerY = reader.ReadDouble();
                save.PlayerZ = reader.ReadDouble();
                save.Yaw = reader.ReadSingle();
                save.Pitch = reader.ReadSingle();
                save.SelectedSlot = reader.ReadInt32();
                save.Hotbar = new int[10];
                for (int i = 0; i < 10; i++) save.Hotbar[i] = reader.ReadInt32();
                save.HotbarCounts = new int[10];
                for (int i = 0; i < 10; i++) save.HotbarCounts[i] = reader.ReadInt32();

                if (version >= 5)
                {
                    save.PlayerHealth = reader.ReadInt32();
                    save.WorldTime = reader.ReadInt64();
                    save.Bag = new InventorySlot[40];
                    for (int i = 0; i < 40; i++)
                    {
                        save.Bag[i] = new InventorySlot { ItemId = reader.ReadInt32(), Count = reader.ReadInt32() };
                    }
                    save.HasHeldStack = reader.ReadBoolean();
                    save.HeldItemId = reader.ReadInt32();
                    save.HeldCount = reader.ReadInt32();
                }
                if (version >= 6) save.GenVersion = reader.ReadInt32();
                if (version >= 7) save.IsMinecraftMode = reader.ReadBoolean();
                if (version >= 9) save.FrontierProgression = reader.ReadBoolean();

                int chunkCount = reader.ReadInt32();
                for (int i = 0; i < chunkCount; i++)
                {
                    var c = new SavedChunk();
                    if (version >= 2) c.Layer = reader.ReadInt32();
                    c.X = reader.ReadInt32();
                    c.Z = reader.ReadInt32();
                    if (version >= 20) c.SectionY = reader.ReadInt32();
                    if (version >= 13)
                    {
                        c.IsDelta = reader.ReadBoolean();
                        if (c.IsDelta)
                        {
                            int deltaCount = reader.ReadInt32();
                            if (deltaCount < 0) throw new InvalidDataException("Negative sparse chunk delta count.");
                            c.DeltaCells = new SavedChunkDeltaCell[deltaCount];
                            int previousIndex = -1;
                            for (int cellIndex = 0; cellIndex < deltaCount; cellIndex++)
                            {
                                int index = reader.ReadInt32();
                                if (index < 0 || index <= previousIndex)
                                    throw new InvalidDataException("Sparse chunk delta indexes are not strictly sorted.");
                                previousIndex = index;
                                c.DeltaCells[cellIndex] = new SavedChunkDeltaCell(index, reader.ReadByte(), reader.ReadByte());
                            }
                        }
                        else
                        {
                            int blen = reader.ReadInt32();
                            c.Blocks = reader.ReadBytes(blen);
                            int mlen = reader.ReadInt32();
                            c.Meta = reader.ReadBytes(mlen);
                        }
                    }
                    else
                    {
                        // v1-v12 chunk payload is unchanged: all records are full arrays.
                        int blen = reader.ReadInt32();
                        c.Blocks = reader.ReadBytes(blen);
                        int mlen = reader.ReadInt32();
                        c.Meta = reader.ReadBytes(mlen);
                    }
                    save.Chunks.Add(c);
                }
                if (version < 20) MigrateLegacySkyChunks(save);

                int mobCount = reader.ReadInt32();
                for (int i = 0; i < mobCount; i++)
                {
                    var m = new SavedMob
                    {
                        Type = reader.ReadString(),
                        X = reader.ReadDouble(),
                        Y = reader.ReadDouble(),
                        Z = reader.ReadDouble(),
                        Yaw = reader.ReadSingle(),
                        Health = reader.ReadInt32(),
                    };
                    if (version >= 4) m.Brute = reader.ReadBoolean();
                    if (version >= 8) m.VehicleMeleeHitCount = reader.ReadInt32();
                    if (version >= 10 && m.Type == "orecart")
                    {
                        m.CargoSlots = new InventorySlot[OreCartEntity.CargoSlotCount];
                        for (int slot = 0; slot < m.CargoSlots.Length; slot++)
                        {
                            m.CargoSlots[slot] = new InventorySlot
                            {
                                ItemId = reader.ReadInt32(),
                                Count = reader.ReadInt32(),
                            };
                        }
                    }
                    else if (!string.Equals(m.Type, "orecart", StringComparison.Ordinal))
                    {
                        // Regular mobs serialize no cargo payload. Keep the in-memory shape aligned
                        // with EntityManager.SaveMobs(), which uses Array.Empty for non-orecarts;
                        // boundary handoff save verification compares this snapshot after read-back.
                        m.CargoSlots = Array.Empty<InventorySlot>();
                    }
                    save.Mobs.Add(m);
                }
                if (version >= 11)
                {
                    int timerCount = reader.ReadInt32();
                    for (int i = 0; i < timerCount; i++)
                    {
                        save.SapTorchTimers.Add(new SavedSapTorchTimer
                        {
                            X = reader.ReadInt32(),
                            Y = reader.ReadInt32(),
                            Z = reader.ReadInt32(),
                            GraceEndTick = reader.ReadInt64(),
                            BurnAtTick = reader.ReadInt64(),
                        });
                    }
                }
                if (version >= 12)
                {
                    save.LinkedPositiveXWorld = reader.ReadString();
                    save.LinkedNegativeXWorld = reader.ReadString();
                    save.LinkedPositiveZWorld = reader.ReadString();
                    save.LinkedNegativeZWorld = reader.ReadString();
                }
                if (version >= 14)
                {
                    int fuseCount = reader.ReadInt32();
                    if (fuseCount < 0) throw new InvalidDataException("Negative bomb fuse count.");
                    for (int i = 0; i < fuseCount; i++)
                    {
                        save.BombFuses.Add(new SavedBombFuse
                        {
                            X = reader.ReadInt32(),
                            Y = reader.ReadInt32(),
                            Z = reader.ReadInt32(),
                            DueWorldTime = reader.ReadInt64(),
                        });
                    }
                }
                if (version >= 15)
                {
                    int projectileCount = reader.ReadInt32();
                    if (projectileCount < 0) throw new InvalidDataException("Negative bomb projectile count.");
                    for (int i = 0; i < projectileCount; i++)
                    {
                        save.BombProjectiles.Add(new SavedBombProjectile
                        {
                            Id = reader.ReadInt64(),
                            X = reader.ReadDouble(),
                            Y = reader.ReadDouble(),
                            Z = reader.ReadDouble(),
                            VelocityX = reader.ReadDouble(),
                            VelocityY = reader.ReadDouble(),
                            VelocityZ = reader.ReadDouble(),
                            DueWorldTime = reader.ReadInt64(),
                        });
                    }
                }
                if (version >= 16)
                {
                    int steveCount = reader.ReadInt32();
                    if (steveCount < 0 || steveCount > save.Mobs.Count)
                        throw new InvalidDataException("Invalid saved Steve state count.");
                    for (int stateIndex = 0; stateIndex < steveCount; stateIndex++)
                    {
                        int mobIndex = reader.ReadInt32();
                        if (mobIndex < 0 || mobIndex >= save.Mobs.Count
                            || !string.Equals(save.Mobs[mobIndex].Type, "steve", StringComparison.Ordinal))
                            throw new InvalidDataException("Steve state refers to a non-Steve mob.");
                        var mob = save.Mobs[mobIndex];
                        mob.SteveInventory = new InventorySlot[SteveMob.InventorySlotCount];
                        for (int slotIndex = 0; slotIndex < mob.SteveInventory.Length; slotIndex++)
                        {
                            mob.SteveInventory[slotIndex] = new InventorySlot
                            {
                                ItemId = reader.ReadInt32(),
                                Count = reader.ReadInt32(),
                            };
                        }
                        mob.SteveBlueprintIndex = reader.ReadInt32();
                        mob.SteveAnchorX = reader.ReadInt32();
                        mob.SteveAnchorY = reader.ReadInt32();
                        mob.SteveAnchorZ = reader.ReadInt32();
                        mob.SteveRotation = reader.ReadInt32();
                        mob.StevePlacedMask = reader.ReadInt64();
                        if (version >= 17)
                        {
                            mob.StevePlannerStatePresent = true;
                            mob.SteveHasSite = reader.ReadBoolean();
                            mob.SteveProjectSeed = reader.ReadInt32();
                            mob.SteveMaterialItemId = reader.ReadInt32();
                            mob.SteveRequiredMaterialCount = reader.ReadInt32();
                            mob.StevePlannerGoal = reader.ReadInt32();
                            mob.StevePlannerChoiceCount = reader.ReadInt32();
                            mob.StevePlannerFailureCount = reader.ReadInt32();
                            mob.StevePlannerFailureCooldownTicks = reader.ReadInt32();
                            mob.StevePlannerLastFailedGoal = reader.ReadInt32();
                            mob.SteveHasExplorationTarget = reader.ReadBoolean();
                            mob.SteveExplorationHold = reader.ReadBoolean();
                            mob.SteveExplorationTargetX = reader.ReadInt32();
                            mob.SteveExplorationTargetY = reader.ReadInt32();
                            mob.SteveExplorationTargetZ = reader.ReadInt32();
                            mob.SteveExplorationOriginX = reader.ReadInt32();
                            mob.SteveExplorationOriginZ = reader.ReadInt32();
                            mob.SteveExplorationRing = reader.ReadInt32();
                            mob.SteveExplorationSector = reader.ReadInt32();
                        }
                        if (version >= 18)
                        {
                            mob.StevePlanSize = reader.ReadInt32();
                            mob.StevePlanMaterialItemId = reader.ReadInt32();
                            mob.StevePlanGeneratorVersion = reader.ReadInt32();
                            int planCellCount = reader.ReadInt32();
                            if (planCellCount < 0 || planCellCount > 63)
                                throw new InvalidDataException("Invalid saved Steve plan cell count.");
                            mob.StevePlanCells = new int[planCellCount * 3];
                            for (int cell = 0; cell < planCellCount; cell++)
                            {
                                mob.StevePlanCells[cell * 3] = reader.ReadInt32();
                                mob.StevePlanCells[cell * 3 + 1] = reader.ReadInt32();
                                mob.StevePlanCells[cell * 3 + 2] = reader.ReadInt32();
                            }
                        }
                    }
                }
                if (version >= 19)
                {
                    int refugeCount = reader.ReadInt32();
                    if (refugeCount < 0 || refugeCount > save.Mobs.Count)
                        throw new InvalidDataException("Invalid saved Steve refuge count.");
                    for (int stateIndex = 0; stateIndex < refugeCount; stateIndex++)
                    {
                        int mobIndex = reader.ReadInt32();
                        if (mobIndex < 0 || mobIndex >= save.Mobs.Count
                            || !string.Equals(save.Mobs[mobIndex].Type, "steve", StringComparison.Ordinal))
                            throw new InvalidDataException("Steve refuge refers to a non-Steve mob.");
                        var mob = save.Mobs[mobIndex];
                        mob.SteveHasHomeRefuge = reader.ReadBoolean();
                        mob.SteveHomeRefugeX = reader.ReadInt32();
                        mob.SteveHomeRefugeY = reader.ReadInt32();
                        mob.SteveHomeRefugeZ = reader.ReadInt32();
                    }
                }
                if (version >= 24)
                {
                    save.CustomContentVersion = reader.ReadInt32();
                    save.CustomBaseStockCount = reader.ReadInt32();
                    save.CustomBlockCount = reader.ReadInt32();
                    if (save.CustomContentVersion != CustomBlockStore.SaveManifestVersion
                        || save.CustomBaseStockCount < 0 || save.CustomBaseStockCount > 256
                        || save.CustomBlockCount < 0 || save.CustomBlockCount > CustomBlockStore.MaxBlocks
                        || save.CustomBaseStockCount + save.CustomBlockCount > 256)
                        throw new InvalidDataException("Invalid v24 custom-content manifest in world save.");
                    for (int i = 0; i < save.CustomBlockCount; i++)
                    {
                        var block = new CustomBlockRecord
                        {
                            Uid = reader.ReadString(),
                            ContentHash = reader.ReadString(),
                            Id = reader.ReadString(),
                            DisplayName = reader.ReadString(),
                        };
                        if (!CustomBlockStore.IsValidUid(block.Uid)
                            || string.IsNullOrWhiteSpace(block.ContentHash)
                            || string.IsNullOrWhiteSpace(block.Id) || block.Id.Length > 64
                            || string.IsNullOrWhiteSpace(block.DisplayName) || block.DisplayName.Length > 48)
                            throw new InvalidDataException("Invalid custom block identity in v24 world save.");
                        block.Faces = new byte[CustomBlockStore.FaceCount][];
                        for (int face = 0; face < CustomBlockStore.FaceCount; face++)
                        {
                            int length = reader.ReadInt32();
                            if (length != CustomBlockStore.PixelBytes)
                                throw new InvalidDataException("Invalid custom block face texture in v24 world save.");
                            block.Faces[face] = reader.ReadBytes(length);
                        }
                        block.Pixels = (byte[])block.Faces[0].Clone();
                        block.Solid = reader.ReadBoolean();
                        block.Opaque = reader.ReadBoolean() ? reader.ReadBoolean() : null;
                        block.Gravity = reader.ReadBoolean();
                        block.LightEmission = reader.ReadInt32();
                        block.Inventory = reader.ReadBoolean();
                        block.Placeable = reader.ReadBoolean();
                        block.Hardness = reader.ReadSingle();
                        block.MapColorOverride = reader.ReadBoolean() ? reader.ReadUInt32() : null;
                        int aliasCount = reader.ReadInt32();
                        if (aliasCount < 0 || aliasCount > 256)
                            throw new InvalidDataException("Invalid custom block alias count in v24 world save.");
                        block.Aliases = new List<string>(aliasCount);
                        for (int alias = 0; alias < aliasCount; alias++)
                        {
                            string value = reader.ReadString();
                            if (string.IsNullOrWhiteSpace(value) || value.Length > 64)
                                throw new InvalidDataException("Invalid custom block alias in v24 world save.");
                            block.Aliases.Add(value);
                        }
                        string computedHash = CustomBlockStore.ComputeContentHash(block);
                        if (!string.Equals(block.ContentHash, computedHash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Custom block content hash does not match its embedded definition.");
                        save.CustomBlocks.Add(block);
                    }
                    string paletteSignature = reader.ReadString();
                    if (string.IsNullOrWhiteSpace(paletteSignature)
                        || !string.Equals(paletteSignature, save.CustomPaletteSignature, StringComparison.Ordinal))
                        throw new InvalidDataException("Custom block palette signature does not match the embedded palette.");
                }
                else if (version >= 21)
                {
                    save.CustomContentVersion = reader.ReadInt32();
                    save.CustomBlockCount = reader.ReadInt32();
                    save.CustomBlockSignature = reader.ReadString();
                    int expectedManifestVersion = version >= 23 ? 3 : version >= 22 ? 2 : 1;
                    if (save.CustomContentVersion != expectedManifestVersion || save.CustomBlockCount < 0
                        || save.CustomBlockCount > CustomBlockStore.MaxBlocks
                        || string.IsNullOrWhiteSpace(save.CustomBlockSignature))
                        throw new InvalidDataException("Invalid custom-content manifest in world save.");
                    if (version >= 22)
                    {
                        save.CustomBlockIdentitySignature = reader.ReadString();
                        if (string.IsNullOrWhiteSpace(save.CustomBlockIdentitySignature))
                            throw new InvalidDataException("Invalid custom block ID identity in world save.");
                    }
                }
                if (version >= 25)
                {
                    save.TerritoryTotalSeconds = reader.ReadDouble();
                    save.TerritoryEstablished = reader.ReadBoolean();
                    save.TerritoryCenterX = reader.ReadInt32();
                    save.TerritoryCenterZ = reader.ReadInt32();

                    int territoryCount = reader.ReadInt32();
                    if (territoryCount < 0 || territoryCount > 200_000)
                        throw new InvalidDataException("Invalid territory chunk count in v25 world save.");
                    for (int i = 0; i < territoryCount; i++)
                    {
                        int x = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        double seconds = reader.ReadDouble();
                        if (!double.IsFinite(seconds) || seconds < 0.0)
                            throw new InvalidDataException("Invalid territory time in v25 world save.");
                        save.TerritoryTime.Add(new SavedChunkTime(x, z, seconds));
                    }

                    save.AttentionNow = reader.ReadDouble();
                    int attentionCount = reader.ReadInt32();
                    if (attentionCount < 0 || attentionCount > 200_000)
                        throw new InvalidDataException("Invalid attention chunk count in v25 world save.");
                    for (int i = 0; i < attentionCount; i++)
                    {
                        int x = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        double score = reader.ReadDouble();
                        double last = reader.ReadDouble();
                        if (!double.IsFinite(score) || !double.IsFinite(last))
                            throw new InvalidDataException("Invalid attention entry in v25 world save.");
                        save.AttentionEntries.Add(new SavedAttentionEntry(x, z, score, last));
                    }

                    int poiCount = reader.ReadInt32();
                    if (poiCount < 0 || poiCount > 100_000)
                        throw new InvalidDataException("Invalid POI count in v25 world save.");
                    for (int i = 0; i < poiCount; i++)
                    {
                        int kind = reader.ReadInt32();
                        int x = reader.ReadInt32();
                        int y = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        if (!Enum.IsDefined(typeof(PoiKind), kind))
                            throw new InvalidDataException("Invalid POI kind in v25 world save.");
                        save.PointsOfInterest.Add(new PointOfInterest((PoiKind)kind, x, y, z));
                    }

                    save.SchedulerTick = reader.ReadInt32();
                    int pendingCount = reader.ReadInt32();
                    if (pendingCount < 0 || pendingCount > 500_000)
                        throw new InvalidDataException("Invalid scheduled tick count in v25 world save.");
                    for (int i = 0; i < pendingCount; i++)
                    {
                        int x = reader.ReadInt32();
                        int y = reader.ReadInt32();
                        int z = reader.ReadInt32();
                        int due = reader.ReadInt32();
                        if (due < 0) throw new InvalidDataException("Invalid scheduled tick due time in v25 world save.");
                        save.SchedulerPending.Add(new SavedSchedulerTick(x, y, z, due));
                    }

                    int dropCount = reader.ReadInt32();
                    if (dropCount < 0 || dropCount > 10_000)
                        throw new InvalidDataException("Invalid dropped item count in v25 world save.");
                    for (int i = 0; i < dropCount; i++)
                    {
                        var drop = new SavedDroppedItem
                        {
                            ItemId = reader.ReadInt32(),
                            Count = reader.ReadInt32(),
                            X = reader.ReadDouble(),
                            Y = reader.ReadDouble(),
                            Z = reader.ReadDouble(),
                            VelocityX = reader.ReadDouble(),
                            VelocityY = reader.ReadDouble(),
                            VelocityZ = reader.ReadDouble(),
                            Age = reader.ReadSingle(),
                            RotX = reader.ReadSingle(),
                            RotY = reader.ReadSingle(),
                            RotZ = reader.ReadSingle(),
                            RotW = reader.ReadSingle(),
                            SpinAxisX = reader.ReadSingle(),
                            SpinAxisY = reader.ReadSingle(),
                            SpinAxisZ = reader.ReadSingle(),
                            SpinSpeed = reader.ReadSingle(),
                            FlyTime = reader.ReadSingle(),
                        };
                        if (drop.ItemId <= 0 || drop.Count <= 0)
                            continue;
                        if (!double.IsFinite(drop.X) || !double.IsFinite(drop.Y) || !double.IsFinite(drop.Z)
                            || !double.IsFinite(drop.VelocityX) || !double.IsFinite(drop.VelocityY) || !double.IsFinite(drop.VelocityZ)
                            || !float.IsFinite(drop.Age) || !float.IsFinite(drop.RotX) || !float.IsFinite(drop.RotY)
                            || !float.IsFinite(drop.RotZ) || !float.IsFinite(drop.RotW)
                            || !float.IsFinite(drop.SpinAxisX) || !float.IsFinite(drop.SpinAxisY)
                            || !float.IsFinite(drop.SpinAxisZ) || !float.IsFinite(drop.SpinSpeed)
                            || !float.IsFinite(drop.FlyTime))
                            throw new InvalidDataException("Invalid dropped item entry in v25 world save.");
                        save.DroppedItems.Add(drop);
                    }
                }
                if (version >= 26)
                {
                    int vehicleCount = reader.ReadInt32();
                    if (vehicleCount < 0 || vehicleCount > save.Mobs.Count)
                        throw new InvalidDataException("Invalid rail vehicle state count in v26 world save.");
                    var vehicleRecords = new bool[save.Mobs.Count];
                    for (int i = 0; i < vehicleCount; i++)
                    {
                        int mobIndex = reader.ReadInt32();
                        if (mobIndex < 0 || mobIndex >= save.Mobs.Count || vehicleRecords[mobIndex]
                            || !IsRailVehicleType(save.Mobs[mobIndex].Type))
                            throw new InvalidDataException("Rail vehicle state refers to an invalid or duplicate mob.");

                        var mob = save.Mobs[mobIndex];
                        mob.VehicleSpeed = reader.ReadSingle();
                        mob.VehicleVelocityX = reader.ReadDouble();
                        mob.VehicleVelocityY = reader.ReadDouble();
                        mob.VehicleVelocityZ = reader.ReadDouble();
                        mob.VehicleFacing = reader.ReadInt32();
                        mob.VehicleLeaderIndex = reader.ReadInt32();
                        mob.VehicleFollowerIndex = reader.ReadInt32();
                        float maxSpeed = IsLocomotiveType(mob.Type) ? 14f : 7f;
                        if (!float.IsFinite(mob.VehicleSpeed) || Math.Abs(mob.VehicleSpeed) > maxSpeed
                            || !double.IsFinite(mob.VehicleVelocityX) || Math.Abs(mob.VehicleVelocityX) > 1000
                            || !double.IsFinite(mob.VehicleVelocityY) || Math.Abs(mob.VehicleVelocityY) > 1000
                            || !double.IsFinite(mob.VehicleVelocityZ) || Math.Abs(mob.VehicleVelocityZ) > 1000
                            || mob.VehicleFacing < -1 || mob.VehicleFacing > 3)
                            throw new InvalidDataException("Invalid rail vehicle motion in v26 world save.");
                        ValidateVehicleLinkIndex(mob.VehicleLeaderIndex, mobIndex, save.Mobs);
                        ValidateVehicleLinkIndex(mob.VehicleFollowerIndex, mobIndex, save.Mobs);
                        mob.HasVehicleState = true;
                        vehicleRecords[mobIndex] = true;
                    }
                    // A coupling endpoint must itself have a motion record. Otherwise the
                    // relationship could bind to a default/legacy vehicle with unknown state.
                    for (int i = 0; i < save.Mobs.Count; i++)
                    {
                        var mob = save.Mobs[i];
                        if (mob.HasVehicleState
                            && ((mob.VehicleLeaderIndex >= 0 && !vehicleRecords[mob.VehicleLeaderIndex])
                                || (mob.VehicleFollowerIndex >= 0 && !vehicleRecords[mob.VehicleFollowerIndex])))
                            throw new InvalidDataException("Rail vehicle coupling refers to a vehicle without saved state.");
                    }
                }
                if (version >= 27)
                {
                    save.HotbarDamage = new int[10];
                    for (int i = 0; i < 10; i++) save.HotbarDamage[i] = ReadDamage(reader);
                    for (int i = 0; i < 40; i++) save.Bag[i].Damage = ReadDamage(reader);
                    save.HeldDamage = ReadDamage(reader);
                    int inventoryMobCount = reader.ReadInt32();
                    if (inventoryMobCount != save.Mobs.Count)
                        throw new InvalidDataException("v27 inventory durability mob count does not match the mob list.");
                    var seenInventoryMob = new bool[save.Mobs.Count];
                    for (int record = 0; record < inventoryMobCount; record++)
                    {
                        int mobIndex = reader.ReadInt32();
                        if (mobIndex < 0 || mobIndex >= save.Mobs.Count || seenInventoryMob[mobIndex])
                            throw new InvalidDataException("Invalid or duplicate v27 mob inventory durability record.");
                        seenInventoryMob[mobIndex] = true;
                        var mob = save.Mobs[mobIndex];
                        int cargoCount = reader.ReadInt32();
                        if (cargoCount != mob.CargoSlots.Length)
                            throw new InvalidDataException("v27 cargo durability slots do not match the saved cargo inventory.");
                        for (int slot = 0; slot < cargoCount; slot++)
                            mob.CargoSlots[slot].Damage = ReadDamage(reader);
                        int steveCount = reader.ReadInt32();
                        if (steveCount != mob.SteveInventory.Length)
                            throw new InvalidDataException("v27 Steve durability slots do not match the saved inventory.");
                        for (int slot = 0; slot < steveCount; slot++)
                            mob.SteveInventory[slot].Damage = ReadDamage(reader);
                    }
                    int dropDamageCount = reader.ReadInt32();
                    if (dropDamageCount != save.DroppedItems.Count)
                        throw new InvalidDataException("v27 dropped-item durability count does not match the saved drops.");
                    for (int i = 0; i < dropDamageCount; i++)
                        save.DroppedItems[i].Damage = ReadDamage(reader);
                }
                if (version >= 28)
                {
                    if (reader.ReadInt32() != SmelterExtensionMagic)
                        throw new InvalidDataException("Missing v28 kiln/forge save extension.");
                    int extensionVersion = reader.ReadInt32();
                    if (extensionVersion != SmelterExtensionVersion)
                        throw new InvalidDataException($"Unsupported kiln/forge save extension version {extensionVersion}.");
                    int stationCount = reader.ReadInt32();
                    if (stationCount < 0 || stationCount > 1_000_000)
                        throw new InvalidDataException("Invalid kiln/forge station count in v28 world save.");
                    var seenStations = new HashSet<(int X, int Y, int Z)>();
                    for (int i = 0; i < stationCount; i++)
                    {
                        var station = new SavedSmelterStation
                        {
                            X = reader.ReadInt32(),
                            Y = reader.ReadInt32(),
                            Z = reader.ReadInt32(),
                            StationBlockId = reader.ReadInt32(),
                            InputItemId = reader.ReadInt32(),
                            InputCount = reader.ReadInt32(),
                            FuelItemId = reader.ReadInt32(),
                            FuelCount = reader.ReadInt32(),
                            OutputItemId = reader.ReadInt32(),
                            OutputCount = reader.ReadInt32(),
                            ActiveFuelId = reader.ReadInt32(),
                            BurnTime = reader.ReadSingle(),
                            Progress = reader.ReadSingle(),
                        };
                        if (!seenStations.Add((station.X, station.Y, station.Z)))
                            throw new InvalidDataException("Duplicate kiln/forge coordinate in v28 world save.");
                        ValidateSavedSmelterStation(station);
                        save.SmelterStations.Add(station);
                    }
                }
                if (version >= 29)
                {
                    if (reader.ReadInt32() != FallingExtensionMagic)
                        throw new InvalidDataException("Missing v29 falling-block save extension.");
                    int extensionVersion = reader.ReadInt32();
                    if (extensionVersion != FallingExtensionVersion)
                        throw new InvalidDataException($"Unsupported falling-block save extension version {extensionVersion}.");
                    int fallingCount = reader.ReadInt32();
                    if (fallingCount < 0 || fallingCount > 1_000_000)
                        throw new InvalidDataException("Invalid falling-block count in v29 world save.");
                    var seenSources = new HashSet<(int X, int Y, int Z)>();
                    for (int i = 0; i < fallingCount; i++)
                    {
                        var falling = new SavedFallingBlock
                        {
                            BlockId = reader.ReadInt32(),
                            Meta = reader.ReadByte(),
                            X = reader.ReadDouble(),
                            Y = reader.ReadDouble(),
                            Z = reader.ReadDouble(),
                            Velocity = reader.ReadSingle(),
                            SourceX = reader.ReadInt32(),
                            SourceY = reader.ReadInt32(),
                            SourceZ = reader.ReadInt32(),
                        };
                        if (falling.BlockId <= 0 || falling.BlockId > byte.MaxValue
                            || !double.IsFinite(falling.X) || !double.IsFinite(falling.Y) || !double.IsFinite(falling.Z)
                            || falling.X < int.MinValue || falling.X >= int.MaxValue
                            || falling.Y < int.MinValue || falling.Y >= int.MaxValue
                            || falling.Z < int.MinValue || falling.Z >= int.MaxValue
                            || falling.X != Math.Truncate(falling.X) || falling.Z != Math.Truncate(falling.Z)
                            || !float.IsFinite(falling.Velocity) || falling.Velocity < 0f || falling.Velocity > 32f
                            || falling.SourceY < ChunkManager.DeepOriginY
                            || falling.SourceY >= ChunkManager.SkyOriginY + ChunkManager.SkyHeight
                            || !seenSources.Add((falling.SourceX, falling.SourceY, falling.SourceZ)))
                            throw new InvalidDataException("Invalid or duplicate falling-block state in v29 world save.");
                        save.FallingBlocks.Add(falling);
                    }
                }
                return save;
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "cubuild_save_load_error.txt"),
                        DateTime.Now + Environment.NewLine + ex + Environment.NewLine);
                }
                catch { }
                return null;
            }
        }

        private static int ReadDamage(BinaryReader reader)
        {
            int damage = reader.ReadInt32();
            if (damage < 0) throw new InvalidDataException("Negative tool damage in v27 world save.");
            return damage;
        }

        private static void ValidateSavedSmelterStation(SavedSmelterStation station)
        {
            int kilnId = BlockRegistry.GetId("kiln");
            int forgeId = BlockRegistry.GetId("forge");
            if (station.StationBlockId != kilnId && station.StationBlockId != forgeId)
                throw new InvalidDataException("Invalid kiln/forge block id in v28 world save.");
            static bool ValidSlot(int itemId, int count) => itemId >= 0 && count >= 0
                && ((itemId == 0 && count == 0) || (itemId > 0 && count > 0));
            if (!ValidSlot(station.InputItemId, station.InputCount)
                || !ValidSlot(station.FuelItemId, station.FuelCount)
                || !ValidSlot(station.OutputItemId, station.OutputCount)
                || station.ActiveFuelId < 0
                || !float.IsFinite(station.BurnTime) || station.BurnTime < 0f
                || !float.IsFinite(station.Progress) || station.Progress < 0f || station.Progress > 1f
                || (station.ActiveFuelId == 0 && station.BurnTime > 0f))
                throw new InvalidDataException("Invalid kiln/forge state in v28 world save.");
        }

        private static bool IsRailVehicleType(string type)
            => type == "cart" || type == "orecart" || IsLocomotiveType(type);

        private static bool IsLocomotiveType(string type)
            => type == "locomotivehot" || type == "locomotivecold";

        private static void ValidateVehicleLinkIndex(int index, int selfIndex, IReadOnlyList<SavedMob> mobs)
        {
            if (index < -1 || index >= mobs.Count || index == selfIndex
                || (index >= 0 && !IsRailVehicleType(mobs[index].Type)))
                throw new InvalidDataException("Rail vehicle coupling refers to an invalid mob index or type.");
        }

        private static void MigrateLegacySkyChunks(WorldSave save)
        {
            const int oldHeight = ChunkManager.SkyHeight;
            const int sectionHeight = ChunkManager.SkySectionHeight;
            const int columnCount = ChunkManager.ChunkSize * ChunkManager.ChunkSize;
            var migrated = new List<SavedChunk>(save.Chunks.Count);
            foreach (var chunk in save.Chunks)
            {
                if (chunk.Layer != ChunkManager.SkyLayer)
                {
                    migrated.Add(chunk);
                    continue;
                }

                if (chunk.IsDelta)
                {
                    var grouped = new SortedDictionary<int, List<SavedChunkDeltaCell>>();
                    foreach (var cell in chunk.DeltaCells)
                    {
                        if (cell.Index < 0 || cell.Index >= columnCount * oldHeight)
                            throw new InvalidDataException("Legacy sky delta index is outside the old full-height chunk.");
                        int column = cell.Index / oldHeight;
                        int localY = cell.Index % oldHeight;
                        int sectionY = localY / sectionHeight;
                        int sectionIndex = column * sectionHeight + localY % sectionHeight;
                        if (!grouped.TryGetValue(sectionY, out var cells))
                            grouped[sectionY] = cells = new List<SavedChunkDeltaCell>();
                        cells.Add(new SavedChunkDeltaCell(sectionIndex, cell.Block, cell.Meta));
                    }
                    foreach (var group in grouped)
                    {
                        group.Value.Sort(static (a, b) => a.Index.CompareTo(b.Index));
                        migrated.Add(new SavedChunk
                        {
                            Layer = chunk.Layer, X = chunk.X, Z = chunk.Z, SectionY = group.Key,
                            IsDelta = true, DeltaCells = group.Value.ToArray(),
                        });
                    }
                    continue;
                }

                int oldLength = columnCount * oldHeight;
                if (chunk.Blocks.Length != oldLength || chunk.Meta.Length != oldLength)
                {
                    throw new InvalidDataException("Legacy sky full-height chunk has an invalid payload length.");
                }

                for (int sectionY = 0; sectionY < ChunkManager.SkySectionCount; sectionY++)
                {
                    var blocks = new byte[columnCount * sectionHeight];
                    var meta = new byte[columnCount * sectionHeight];
                    for (int column = 0; column < columnCount; column++)
                    {
                        int oldBase = column * oldHeight + sectionY * sectionHeight;
                        int newBase = column * sectionHeight;
                        Buffer.BlockCopy(chunk.Blocks, oldBase, blocks, newBase, sectionHeight);
                        Buffer.BlockCopy(chunk.Meta, oldBase, meta, newBase, sectionHeight);
                    }
                    migrated.Add(new SavedChunk
                    {
                        Layer = chunk.Layer, X = chunk.X, Z = chunk.Z, SectionY = sectionY,
                        Blocks = blocks, Meta = meta,
                    });
                }
            }
            save.Chunks = migrated;
        }
    }
}
