using System;

namespace Cubuild
{
    /// <summary>
    /// First bluestone battery experiment: shimmerrock stores charge in its existing metadata
    /// byte, emits that many light levels, and loses one level on each scheduled interval.
    /// </summary>
    public sealed class BluestoneBatterySimulation
    {
        public const int MaxCharge = 15;
        public const int DecayIntervalTicks = 20 * 90;

        private static readonly int ShimmerrockId = BlockRegistry.GetId("shimmerrock");
        private readonly ChunkManager _manager;
        private readonly BlockTickScheduler _scheduler;
        private readonly Func<bool> _isAuthoritative;
        private readonly Action<int, int, int, int, int>? _blockEdited;

        public BluestoneBatterySimulation(ChunkManager manager, BlockTickScheduler scheduler,
            Func<bool> isAuthoritative, Action<int, int, int, int, int>? blockEdited)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
            _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
            _isAuthoritative = isAuthoritative ?? throw new ArgumentNullException(nameof(isAuthoritative));
            _blockEdited = blockEdited;
        }

        /// <summary>Starts/restarts decay for a charged shimmerrock. Other cells are left alone:
        /// the scheduler timer is shared by every per-block simulation for a cell, so cancelling
        /// here would destroy fluid/gravity ticks another simulation just scheduled for this
        /// cell. A stale battery timer is harmless - TickBlock revalidates the block and returns.</summary>
        public void OnBlockChanged(int x, int y, int z)
        {
            if (!_isAuthoritative())
            {
                return;
            }

            if (_manager.TryGetLoadedBlockAndMeta(x, y, z, out int id, out byte meta)
                && id == ShimmerrockId && meta > 0)
            {
                _scheduler.Reschedule(x, y, z, DecayIntervalTicks);
            }
        }

        /// <summary>Scheduled battery update. Unloaded batteries keep a future wake-up instead
        /// of losing their timer; their charge is only touched while their chunk is resident.</summary>
        public void TickBlock(int x, int y, int z)
        {
            if (!_isAuthoritative()) return;
            if (!_manager.TryGetLoadedBlockAndMeta(x, y, z, out int id, out byte meta))
            {
                _scheduler.Reschedule(x, y, z, DecayIntervalTicks);
                return;
            }
            if (id != ShimmerrockId || meta == 0) return;

            byte nextMeta = (byte)(meta - 1);
            if (!_manager.TrySetBlockLoadedOnly(x, y, z, id, nextMeta)) return;

            if (nextMeta > 0)
                _scheduler.Reschedule(x, y, z, DecayIntervalTicks);
            _blockEdited?.Invoke(x, y, z, id, nextMeta);
        }
    }
}
