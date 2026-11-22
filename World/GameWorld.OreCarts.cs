using System;

namespace Cubuild
{
    /// <summary>
    /// Ore carts: setting one down on a rail. Exactly the minecart's placement (see
    /// GameWorld.Carts.cs) minus the boarding - an ore cart has no seat and no throttle, so
    /// there is nothing to mount. Its only control is physical: walk into it to shove it.
    /// </summary>
    public sealed partial class GameWorld : IDisposable
    {
        private static int OreCartItemId => ItemRegistry.TryGet("orecart", out var d) ? d.NumericId : 0;

        public bool HoldingOreCart => OreCartItemId > 0 && SelectedBlock == OreCartItemId;

        /// <summary>Finds the ore cart under the crosshair, unless a solid block is in front of it.</summary>
        public bool TryPickOreCart(Point3D origin, Point3D direction, out OreCartEntity? cart)
        {
            cart = null;
            if (!Entities.TryPickOreCart(origin, direction, out var target, out double cartDistance) || target == null)
                return false;
            var block = TryPickBlockIgnoringEntities(origin, direction, out double blockDistance);
            if (block.HasValue && blockDistance <= cartDistance) return false;
            cart = target;
            return true;
        }

        /// <summary>Inventory-style cargo click. A right-click on a one-item cargo stack takes
        /// that item just like a right-click on any other single-item slot.</summary>
        public void OreCartCursorClickSlot(OreCartEntity? cart, int slot, bool rightClick)
        {
            if (cart == null || (uint)slot >= OreCartEntity.CargoSlotCount) return;
            if (rightClick && !HeldStack.HasValue)
            {
                var cargo = cart.CargoSlots[slot];
                if (cargo.ItemId > 0 && cargo.Count == 1 && cargo.Damage == 0
                    && cart.TakeCargo(slot, cargo.ItemId, 1) == 1)
                {
                    HeldStack = (cargo.ItemId, 1);
                    HeldDurability = 0;
                    return;
                }
            }
            cart.CursorClickSlot(slot, rightClick, this);
        }

        /// <summary>
        /// Right-click while holding an ore cart sets it down on the rail under the crosshair
        /// (or on the block face you're pointing at, if it's a rail). Returns true when the
        /// click was consumed so the caller skips normal block placement. Unlike
        /// <see cref="TryPlaceCart"/> there is no matching board toggle: ore carts stay put.
        /// </summary>
        public bool TryPlaceOreCart(Point3D origin, Point3D direction)
        {
            if (!HoldingOreCart) return false;

            // Prefer the face we're aiming at, if that face belongs to a rail.
            var pick = TryPickBlock(origin, direction);
            if (pick.HasValue)
            {
                var rem = pick.Value.Remove;
                if (Chunks.TryGetLoadedBlock(rem.x, rem.y, rem.z, out int hitId) && hitId == RailBlockId)
                {
                    if (Entities.AddMobAt("orecart", new Point3D(rem.x + 0.5, rem.y + 0.55, rem.z + 0.5), LocalPlayer.Yaw))
                    {
                        TryConsumeFromInventory(OreCartItemId, 1);
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
