using System;
using System.Collections.Generic;

namespace Cubuild
{
    public sealed partial class GameWorld : IDisposable
    {
        // ---- kiln / furnace smelting -----------------------------------------------
        // Each placed station owns its inventory and processing state. The UI merely selects a
        // coordinate; world simulation advances all stations whose chunks are currently loaded.

        private static readonly int _idKiln = BlockRegistry.GetId("kiln");
        private static readonly int _idForge = BlockRegistry.GetId("forge");
        private readonly Dictionary<(int X, int Y, int Z), SmelterState> _smelters = new();
        private (int X, int Y, int Z)? _openSmelterPosition;

        private sealed class SmelterState
        {
            public int StationBlockId;
            public (int ItemId, int Count)? Input, Fuel, Output;
            public int ActiveFuelId;
            public float BurnTime, Progress;
        }

        private SmelterState? CurrentSmelter
            => _openSmelterPosition is { } pos && _smelters.TryGetValue(pos, out var station) ? station : null;

        /// <summary>True when the block under the crosshair is a kiln or forge (opens the screen).</summary>
        public bool TryPickSmelter(Point3D origin, Point3D direction, out int blockId, out (int X, int Y, int Z) position)
        {
            blockId = 0;
            position = default;
            var pick = TryPickBlock(origin, direction);
            if (!pick.HasValue) return false;
            var pos = pick.Value.Remove;
            if (!Chunks.TryGetLoadedBlock(pos.x, pos.y, pos.z, out blockId)) return false;
            if (blockId != _idKiln && blockId != _idForge) return false;
            position = (pos.x, pos.y, pos.z);
            return true;
        }

        /// <summary>True while a kiln screen is open.</summary>
        public bool SmeltOpen { get; private set; }
        /// <summary>The specific kiln/forge station currently in use.</summary>
        public int SmeltStationBlockId => CurrentSmelter?.StationBlockId ?? 0;
        private string SmeltStationName => SmeltStationBlockId == _idForge ? "forge" : "kiln";

        /// <summary>Stack waiting to be smelted (consumed from the top, one at a time).</summary>
        public (int ItemId, int Count)? SmeltInput
        {
            get => CurrentSmelter?.Input;
            private set { if (CurrentSmelter is { } station) station.Input = value; }
        }

        /// <summary>Stack being burnt for heat.</summary>
        public (int ItemId, int Count)? SmeltFuel
        {
            get => CurrentSmelter?.Fuel;
            private set { if (CurrentSmelter is { } station) station.Fuel = value; }
        }

        /// <summary>Finished goods waiting to be collected.</summary>
        public (int ItemId, int Count)? SmeltOutput
        {
            get => CurrentSmelter?.Output;
            private set { if (CurrentSmelter is { } station) station.Output = value; }
        }

        /// <summary>Why the last kiln click was rejected, or empty when the last action worked.</summary>
        public string SmeltStatus { get; private set; } = "";

        /// <summary>Seconds of heat left in the current fuel unit.</summary>
        public float SmeltBurnTime
        {
            get => CurrentSmelter?.BurnTime ?? 0f;
            private set { if (CurrentSmelter is { } station) station.BurnTime = value; }
        }

        /// <summary>
        /// The fuel item CURRENTLY burning, which outlives the stack it came from: consuming
        /// the last coal pops SmeltFuel to null, but the coal is still lit for its remaining
        /// burn seconds. The flame gauge must read this, not SmeltFuel, or it blanks at the
        /// exact moment the fuel is running out.
        /// </summary>
        public int SmeltActiveFuelId
        {
            get => CurrentSmelter?.ActiveFuelId ?? 0;
            private set { if (CurrentSmelter is { } station) station.ActiveFuelId = value; }
        }

        /// <summary>0..1 progress through the current item being smelted.</summary>
        public float SmeltProgress
        {
            get => CurrentSmelter?.Progress ?? 0f;
            private set { if (CurrentSmelter is { } station) station.Progress = value; }
        }

        /// <summary>0..1 progress through the current fuel unit (for the flame gauge).</summary>
        public float SmeltBurnProgress
            => SmeltActiveFuelId > 0 && SmeltBurnTime > 0f
                ? Math.Clamp(SmeltBurnTime / SmeltRegistry.FuelSeconds(SmeltActiveFuelId), 0f, 1f)
                : 0f;

        /// <summary>What the current input would produce, or null when it can't smelt.</summary>
        public SmeltRecipe? SmeltRecipeForInput => SmeltInput is { } i ? SmeltRegistry.Find(i.ItemId, SmeltStationName) : null;

        public void OpenSmelter(int stationBlockId, int x, int y, int z)
        {
            int station = stationBlockId == _idForge ? _idForge : _idKiln;
            var pos = (x, y, z);
            if (_smelters.TryGetValue(pos, out var existing) && existing.StationBlockId != station)
                RecoverSmelter(pos);
            if (!_smelters.ContainsKey(pos)) _smelters[pos] = new SmelterState { StationBlockId = station };
            _openSmelterPosition = pos;
            SmeltStatus = "";
            SmeltOpen = true;
        }

        /// <summary>Closes the screen without changing the placed station's contents.</summary>
        public void CloseSmelter()
        {
            _openSmelterPosition = null;
            SmeltStatus = "";
            SmeltOpen = false;
        }

        private const double FreightCartRange = 4.5;

        private static string FreightItemLabel(int itemId)
            => ItemRegistry.GetName(itemId).Replace('_', ' ');

        /// <summary>Finds the closest safely parked ore cart beside the open station.</summary>
        private OreCartEntity? FindNearbyFreightCart()
        {
            if (_openSmelterPosition is not { } stationPosition) return null;
            double sx = stationPosition.X + 0.5;
            double sy = stationPosition.Y + 0.5;
            double sz = stationPosition.Z + 0.5;
            double bestDistanceSq = FreightCartRange * FreightCartRange;
            OreCartEntity? best = null;

            foreach (var mob in Entities.Mobs)
            {
                if (mob is not OreCartEntity cart || !cart.IsSafelyParked) continue;
                double dx = cart.Position.X - sx;
                double dy = cart.Position.Y + cart.Height * 0.5 - sy;
                double dz = cart.Position.Z - sz;
                double distanceSq = dx * dx + dy * dy + dz * dz;
                if (distanceSq > bestDistanceSq) continue;
                bestDistanceSq = distanceSq;
                best = cart;
            }
            return best;
        }

        private OreCartEntity? RequireNearbyFreightCart()
        {
            var cart = FindNearbyFreightCart();
            if (cart == null) SmeltStatus = "No parked ore cart within 4.5 blocks.";
            return cart;
        }

        /// <summary>Loads compatible, weight-bearing smeltable cargo into the active input.</summary>
        public void LoadSmeltInputFromNearbyOreCart()
        {
            if (!SmeltOpen || CurrentSmelter == null) return;
            var cart = RequireNearbyFreightCart();
            if (cart == null) return;

            var input = SmeltInput;
            int inputId = input?.ItemId ?? 0;
            int cap = inputId > 0
                ? Math.Min(GameWorld.MaxStackSize, ItemRegistry.StackSizeOf(inputId))
                : 0;
            int room = inputId > 0 ? Math.Max(0, cap - input!.Value.Count) : int.MaxValue;
            int loaded = 0, loadedItemId = 0;

            for (int i = 0; i < OreCartEntity.CargoSlotCount && room > 0; i++)
            {
                var cargo = cart.CargoSlots[i];
                if (cargo.ItemId <= 0 || cargo.Count <= 0 || cargo.Damage != 0
                    || ItemRegistry.WeightOf(cargo.ItemId) <= 0
                    || SmeltRegistry.Find(cargo.ItemId, SmeltStationName) == null
                    || (inputId > 0 && cargo.ItemId != inputId)) continue;

                if (inputId == 0)
                {
                    inputId = cargo.ItemId;
                    cap = Math.Min(GameWorld.MaxStackSize, ItemRegistry.StackSizeOf(inputId));
                    room = cap;
                }
                int take = Math.Min(cargo.Count, room);
                if (take <= 0) continue;
                // No world tick can interleave this UI action. Commit the station side only for
                // the exact quantity the cart confirms it removed.
                int removed = cart.TakeCargo(i, inputId, take);
                if (removed <= 0) continue;
                loaded += removed;
                loadedItemId = inputId;
                room -= removed;
            }

            if (loaded <= 0)
            {
                bool hasSmeltable = false;
                for (int i = 0; i < OreCartEntity.CargoSlotCount; i++)
                {
                    var cargo = cart.CargoSlots[i];
                    if (cargo.ItemId > 0 && cargo.Count > 0 && cargo.Damage == 0
                        && ItemRegistry.WeightOf(cargo.ItemId) > 0
                        && SmeltRegistry.Find(cargo.ItemId, SmeltStationName) != null)
                    {
                        hasSmeltable = true;
                        break;
                    }
                }
                SmeltStatus = input is { } occupied && hasSmeltable
                    ? "Input is full or contains a different item."
                    : hasSmeltable ? "No compatible cargo could be loaded."
                    : "No compatible smeltable cargo in the parked cart.";
                return;
            }

            int newCount = (input?.Count ?? 0) + loaded;
            SetSmeltInput((loadedItemId, newCount));
            SmeltStatus = $"Loaded {loaded} {FreightItemLabel(loadedItemId)} from ore cart.";
        }

        /// <summary>Stores as much finished output as fits in the nearby parked ore cart.</summary>
        public void StoreSmeltOutputInNearbyOreCart()
        {
            if (!SmeltOpen || CurrentSmelter == null) return;
            if (SmeltOutput is not { Count: > 0 } output)
            {
                SmeltStatus = "There is no finished output to store.";
                return;
            }
            if (ItemRegistry.WeightOf(output.ItemId) <= 0)
            {
                SmeltStatus = "This output cannot be carried in an ore cart.";
                return;
            }

            var cart = RequireNearbyFreightCart();
            if (cart == null) return;
            int stored = cart.StoreCargo(output.ItemId, output.Count);
            if (stored <= 0)
            {
                SmeltStatus = "Ore cart cargo is full or incompatible.";
                return;
            }
            SmeltOutput = output.Count > stored ? (output.ItemId, output.Count - stored) : null;
            SmeltStatus = $"Stored {stored} {FreightItemLabel(output.ItemId)} in ore cart.";
        }

        /// <summary>Changing the input item resets partial progress; adding/removing from
        /// the same stack keeps it.</summary>
        private void SetSmeltInput((int ItemId, int Count)? value)
        {
            if (!SmeltInput.HasValue || !value.HasValue ||
                SmeltInput.Value.ItemId != value.Value.ItemId)
            {
                SmeltProgress = 0f;
            }
            SmeltInput = value;
        }

        /// <summary>Validates a held item for the input/fuel slot and records a readable
        /// reason when it is refused (e.g. raw ore in a kiln needs a forge).</summary>
        private bool SmeltAccepts(int itemId, bool isInput)
        {
            if (!isInput)
            {
                if (SmeltRegistry.IsFuel(itemId)) return true;
                SmeltStatus = "That isn't fuel.";
                return false;
            }

            if (SmeltRegistry.Find(itemId, SmeltStationName) != null) return true;

            string other = SmeltStationName == "forge" ? "Kiln" : "Forge";
            SmeltStatus = SmeltRegistry.Find(itemId, other.ToLowerInvariant()) != null
                ? "That needs the " + other + "."
                : "That item can't be smelted.";
            return false;
        }

        /// <summary>Inventory-style click on one of the three kiln cells.</summary>
        /// <paramref name="slot"/>: 0 = input, 1 = fuel, 2 = output (collect only).</summary>
        public void SmeltClickSlot(int slot, bool rightClick)
        {
            if (slot == 2)
            {
                CollectSmeltOutput(rightClick);
                return;
            }
            if (slot != 0 && slot != 1) return;

            // Smelt slots store item/count pairs only, so don't move a worn instance into them.
            if (HeldDurability > 0)
            {
                SmeltStatus = "Tools cannot be placed in a kiln or forge.";
                return;
            }

            var held = HeldStack;
            bool isInput = slot == 0;
            var current = isInput ? SmeltInput : SmeltFuel;

            void SetSlot((int ItemId, int Count)? value)
            {
                SmeltStatus = "";
                if (isInput)
                {
                    SetSmeltInput(value);
                }
                else
                {
                    SmeltFuel = value;
                    if (value is not { Count: > 0 })
                    {
                        SmeltBurnTime = 0f;
                        SmeltActiveFuelId = 0;
                    }
                }
            }

            if (!rightClick)
            {
                if (held.HasValue)
                {
                    // Fuel only accepts fuel; the input only accepts something smeltable.
                    if (!SmeltAccepts(held.Value.ItemId, isInput)) return;

                    int heldId = held.Value.ItemId, heldCount = held.Value.Count;
                    if (current is { } c && c.ItemId == heldId)
                    {
                        int cap = ItemRegistry.StackSizeOf(heldId);
                        int add = Math.Min(heldCount, cap - c.Count);
                        if (add > 0)
                        {
                            SetSlot((heldId, c.Count + add));
                            int left = heldCount - add;
                            HeldStack = left > 0 ? (heldId, left) : null;
                        }
                        else SmeltStatus = "That station slot is full.";
                    }
                    else
                    {
                        SetSlot((heldId, heldCount));
                        HeldStack = current is { ItemId: > 0 } cc ? (cc.ItemId, cc.Count) : null;
                    }
                }
                else if (current is { ItemId: > 0 } c2)
                {
                    HeldStack = (c2.ItemId, c2.Count);
                    SetSlot(null);
                }
            }
            else
            {
                if (held.HasValue)
                {
                    if (!SmeltAccepts(held.Value.ItemId, isInput)) return;

                    int heldId = held.Value.ItemId;
                    if (current is { ItemId: > 0 } c && c.ItemId == heldId)
                    {
                        // Right-click adds one to an existing same-item stack.
                        int cap = ItemRegistry.StackSizeOf(heldId);
                        if (c.Count < cap)
                        {
                            SetSlot((heldId, c.Count + 1));
                            int left = held.Value.Count - 1;
                            HeldStack = left > 0 ? (heldId, left) : null;
                        }
                        else SmeltStatus = "That station slot is full.";
                    }
                    else if (current is not { ItemId: > 0 })
                    {
                        SetSlot((heldId, 1));
                        int left = held.Value.Count - 1;
                        HeldStack = left > 0 ? (heldId, left) : null;
                    }
                    // A different item already in the slot: leave both alone and explain why.
                    else SmeltStatus = "That slot contains a different item.";
                }
                else if (current is { ItemId: > 0 } c3)
                {
                    // Right-click takes one back onto the cursor, including the last one.
                    int left = c3.Count - 1;
                    SetSlot(left > 0 ? (c3.ItemId, left) : null);
                    HeldStack = (c3.ItemId, 1);
                }
            }
        }

        private void CollectSmeltOutput(bool all)
        {
            if (SmeltOutput is not { } o)
            {
                SmeltStatus = "There is no finished output to collect.";
                return;
            }
            var held = HeldStack;
            int cap = ItemRegistry.StackSizeOf(o.ItemId);
            if (held.HasValue && held.Value.ItemId != o.ItemId)
            {
                SmeltStatus = "The cursor must be empty or hold the same item.";
                return;
            }
            int room = cap - (held?.Count ?? 0);
            if (room <= 0)
            {
                SmeltStatus = "The cursor stack is full.";
                return;
            }
            int take = all ? Math.Min(o.Count, room) : Math.Min(1, room);
            if (take <= 0) return;
            HeldStack = (o.ItemId, (held?.Count ?? 0) + take);
            SmeltOutput = o.Count - take > 0 ? (o.ItemId, o.Count - take) : null;
            SmeltStatus = "";
        }

        private bool SmeltOutputHasRoom(SmeltRecipe recipe)
        {
            if (SmeltOutput is not { } o) return true;
            return o.ItemId == recipe.OutputItemId
                && o.Count < ItemRegistry.StackSizeOf(o.ItemId);
        }

        /// <summary>
        /// Advances every station in a loaded chunk. Unloaded stations are intentionally left
        /// untouched until their chunk becomes resident again.
        /// </summary>
        public void TickSmelter(float dt)
        {
            if (!IsAuthoritative || dt <= 0f || _smelters.Count == 0) return;
            var previous = _openSmelterPosition;
            var positions = new List<(int X, int Y, int Z)>(_smelters.Keys);
            foreach (var pos in positions)
            {
                if (!_smelters.TryGetValue(pos, out var station)) continue;
                if (!Chunks.TryGetLoadedBlock(pos.X, pos.Y, pos.Z, out int blockId)) continue;
                if (blockId != station.StationBlockId)
                {
                    RecoverSmelter(pos);
                    continue;
                }
                _openSmelterPosition = pos;
                TickCurrentSmelter(dt);
            }
            _openSmelterPosition = previous is { } prior && _smelters.ContainsKey(prior) ? prior : null;
        }

        private void TickCurrentSmelter(float dt)
        {
            if (CurrentSmelter == null) return;

            var recipe = SmeltRecipeForInput;
            if (recipe == null)
            {
                // Nothing to smelt. Extinguish rather than freezing the gauge: without this the
                // flame stayed part-lit forever, claiming fuel was burning while none was,
                // because the early return skipped the burn/clear steps below.
                SmeltActiveFuelId = 0;
                SmeltBurnTime = 0f;
                SmeltProgress = 0f;
                return;
            }

            // A finished product waiting for room stays at 100% and stops burning more fuel
            // until the player collects it.
            if (SmeltProgress >= 1f && !SmeltOutputHasRoom(recipe))
                return;

            // Light the next fuel unit when the previous one is spent.
            if (SmeltBurnTime <= 0f)
            {
                SmeltActiveFuelId = 0;
                if (SmeltFuel is { ItemId: > 0 } f && SmeltRegistry.FuelSeconds(f.ItemId) > 0f)
                {
                    SmeltBurnTime = SmeltRegistry.FuelSeconds(f.ItemId);
                    SmeltActiveFuelId = f.ItemId;
                    SmeltFuel = (f.ItemId, f.Count - 1);
                    if (SmeltFuel.Value.Count <= 0) SmeltFuel = null;
                }
                else
                {
                    SmeltProgress = 0f;
                    return;                     // nothing to burn: the smelt stalls
                }
            }

            float spend = Math.Min(dt, SmeltBurnTime);
            SmeltBurnTime -= spend;
            if (SmeltBurnTime <= 0f) SmeltActiveFuelId = 0;
            SmeltProgress += spend / recipe.Time;

            // At most one item finishes per tick, which keeps the output stack a clean 1:1
            // with the input and avoids a burst of completions on a long frame.
            if (SmeltProgress >= 1f)
            {
                if (!SmeltOutputHasRoom(recipe))
                {
                    SmeltProgress = 1f;
                    return;                     // output is blocked - wait for it to be taken
                }

                if (SmeltOutput is { } o2)
                    SmeltOutput = (recipe.OutputItemId, o2.Count + 1);
                else
                    SmeltOutput = (recipe.OutputItemId, 1);

                SmeltProgress = 0f;
                if (SmeltInput is { } inp)
                {
                    int left = inp.Count - 1;
                    SetSmeltInput(left > 0 ? (inp.ItemId, left) : null);
                }
            }
        }

        /// <summary>Block-edit listener: remove station state before producing any contents drops.</summary>
        private void OnSmelterBlockEdited(int x, int y, int z, int blockId, int meta)
        {
            var pos = (x, y, z);
            if (_smelters.TryGetValue(pos, out var station) && blockId != station.StationBlockId)
                RecoverSmelter(pos);
        }

        private void RecoverSmelter((int X, int Y, int Z) pos)
        {
            if (!_smelters.Remove(pos, out var station)) return;
            if (_openSmelterPosition == pos)
            {
                _openSmelterPosition = null;
                SmeltOpen = false;
                SmeltStatus = "";
            }
            if (!IsAuthoritative) return;
            var dropAt = new Point3D(pos.X + 0.5, pos.Y + 0.5, pos.Z + 0.5);
            if (station.Input is { Count: > 0 } input) SpawnItemDrop(input.ItemId, input.Count, dropAt);
            if (station.Fuel is { Count: > 0 } fuel) SpawnItemDrop(fuel.ItemId, fuel.Count, dropAt);
            if (station.Output is { Count: > 0 } output) SpawnItemDrop(output.ItemId, output.Count, dropAt);
        }

        public List<SavedSmelterStation> CaptureSmelterStations()
        {
            var result = new List<SavedSmelterStation>(_smelters.Count);
            foreach (var pair in _smelters)
            {
                var state = pair.Value;
                result.Add(new SavedSmelterStation
                {
                    X = pair.Key.X, Y = pair.Key.Y, Z = pair.Key.Z,
                    StationBlockId = state.StationBlockId,
                    InputItemId = state.Input?.ItemId ?? 0, InputCount = state.Input?.Count ?? 0,
                    FuelItemId = state.Fuel?.ItemId ?? 0, FuelCount = state.Fuel?.Count ?? 0,
                    OutputItemId = state.Output?.ItemId ?? 0, OutputCount = state.Output?.Count ?? 0,
                    ActiveFuelId = state.ActiveFuelId, BurnTime = state.BurnTime, Progress = state.Progress,
                });
            }
            result.Sort(static (a, b) => a.X != b.X ? a.X.CompareTo(b.X)
                : a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.Z.CompareTo(b.Z));
            return result;
        }

        public void RestoreSmelterStations(IEnumerable<SavedSmelterStation> stations)
        {
            _smelters.Clear();
            _openSmelterPosition = null;
            SmeltOpen = false;
            SmeltStatus = "";
            foreach (var saved in stations)
            {
                var state = new SmelterState
                {
                    StationBlockId = saved.StationBlockId,
                    Input = saved.InputCount > 0 ? (saved.InputItemId, saved.InputCount) : null,
                    Fuel = saved.FuelCount > 0 ? (saved.FuelItemId, saved.FuelCount) : null,
                    Output = saved.OutputCount > 0 ? (saved.OutputItemId, saved.OutputCount) : null,
                    ActiveFuelId = saved.ActiveFuelId,
                    BurnTime = saved.BurnTime,
                    Progress = saved.Progress,
                };
                _smelters.Add((saved.X, saved.Y, saved.Z), state);
            }
        }
    }
}
