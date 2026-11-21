namespace Cubuild
{
    public sealed partial class GameWorld
    {
        /// <summary>Uses one bluestone crystal on a targeted shimmerrock. Returns true when the
        /// crystal/target combination was recognized, including a full or unaffordable target,
        /// so the caller can show feedback without falling through to block placement.</summary>
        public bool TryUseBluestoneBattery(Point3D origin, Point3D direction,
            out string feedback, out bool charged)
        {
            feedback = string.Empty;
            charged = false;
            int crystalId = ItemRegistry.GetId("bluestone");
            if (SelectedBlock != crystalId) return false;

            var pick = TryPickBlock(origin, direction);
            if (!pick.HasValue) return false;
            var target = pick.Value.Remove;
            if (!Chunks.TryGetLoadedBlockAndMeta(target.x, target.y, target.z, out int id, out byte meta)
                || id != BlockRegistry.GetId("shimmerrock")) return false;

            if (meta >= BluestoneBatterySimulation.MaxCharge)
            {
                feedback = $"Shimmerrock is fully charged ({BluestoneBatterySimulation.MaxCharge}/{BluestoneBatterySimulation.MaxCharge}).";
                return true;
            }
            if (!IsCreative && InventoryCount(crystalId) < 1)
            {
                feedback = "You need Bluestone to charge shimmerrock.";
                return true;
            }

            byte fullCharge = (byte)BluestoneBatterySimulation.MaxCharge;
            if (!Chunks.TrySetBlock(target.x, target.y, target.z, id, fullCharge)) return false;
            if (!IsCreative && !TryConsumeFromInventory(crystalId, 1))
            {
                // InventoryCount above is checked on the same simulation thread; this is a
                // defensive rollback in case a future inventory hook makes consumption fail.
                Chunks.TrySetBlock(target.x, target.y, target.z, id, meta);
                BlockTicks?.OnBlockChanged(target.x, target.y, target.z);
                feedback = "Could not consume Bluestone; shimmerrock was not charged.";
                return true;
            }

            BlockTicks?.OnBlockChanged(target.x, target.y, target.z);
            Mesher.RequestImmediateRemesh(ChunkManager.GetChunkKeyForWorldPosition(target.x, target.y, target.z));
            BlockEdited?.Invoke(target.x, target.y, target.z, id, fullCharge);
            feedback = $"Shimmerrock charged: {fullCharge}/{BluestoneBatterySimulation.MaxCharge}.";
            charged = true;
            return true;
        }
    }
}
