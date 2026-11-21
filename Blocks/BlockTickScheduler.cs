using System;
using System.Collections.Generic;

namespace Cubuild
{
    /// <summary>
    /// The engine's scheduled-tick list. Fluid updates are bucketed per
    /// chunk (duplicates collapse to one entry) and fire at MC's fixed 20 ticks/second, so water
    /// spreads at exactly the same speed as the reference even though the render loop runs free.
    /// After each batch the mesh scheduler is flushed so touched chunks remesh immediately.
    /// </summary>
    public sealed class BlockTickScheduler
    {
        private const double TickIntervalSeconds = 1.0 / 20.0;
        // Hard per-tick budget so a huge disturbance (say, draining the ocean) can't stall a
        // frame; leftover due updates simply wait for the next tick, like MC's 100-update cap.
        private const int MaxUpdatesPerTick = 2048;

        private readonly ChunkManager _manager;
        private readonly MeshScheduler _meshScheduler;
        private readonly FluidSimulation _fluid;
        private readonly LavaSimulation _lava;
        private readonly FluidInteraction _interaction;
        private readonly GravitySimulation _gravity;
        private readonly GrassSpreadSimulation _grass;
        private readonly SaplingGrowthSimulation _sapling;
        private readonly BluestoneBatterySimulation _bluestoneBattery;
        private readonly Dictionary<ChunkCoordinates, Dictionary<(int x, int y, int z), int>> _pending = new();
        // Min-heap of (dueTick, cell) so TickOnce pops only entries that are actually due instead
        // of scanning the whole _pending tree every tick (FPS roadmap #5). The bucket dict keeps
        // duplicate-schedule collapsing and per-chunk cleanup; the heap is the work queue.
        private readonly PriorityQueue<(int due, int x, int y, int z), int> _queue = new();
        private readonly List<ChunkCoordinates> _emptyBuckets = new();
        private int _tick;
        private double _accumulator;
        public int CurrentTick => _tick;

        public BlockTickScheduler(ChunkManager manager, MeshScheduler meshScheduler,
            Func<bool>? isAuthoritative = null, Action<int, int, int, int, int>? blockEdited = null)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
            _meshScheduler = meshScheduler ?? throw new ArgumentNullException(nameof(meshScheduler));
            _fluid = new FluidSimulation(manager, this);
            _lava = new LavaSimulation(manager, this);
            _interaction = new FluidInteraction(manager, this);
            _gravity = new GravitySimulation(manager, this, meshScheduler);
            _grass = new GrassSpreadSimulation(manager, this);
            _sapling = new SaplingGrowthSimulation(manager, this);
            _bluestoneBattery = new BluestoneBatterySimulation(manager, this,
                isAuthoritative ?? (() => true), blockEdited);
        }

        public FluidSimulation Fluid => _fluid;
        public LavaSimulation Lava => _lava;
        public FluidInteraction Interaction => _interaction;
        public GravitySimulation Gravity => _gravity;
        public GrassSpreadSimulation Grass => _grass;
        public SaplingGrowthSimulation Sapling => _sapling;
        public BluestoneBatterySimulation BluestoneBattery => _bluestoneBattery;

        /// <summary>True when a falling block currently occupies the cell (placement should wait).</summary>
        public bool IsCellOccupiedByFalling(int x, int y, int z) => _gravity.IsCellOccupiedByFalling(x, y, z);

        /// <summary>Schedule <paramref name="cell"/> to tick in <paramref name="delayTicks"/>
        /// game ticks. Duplicate schedules collapse; only the earliest due time survives.</summary>
        public void Schedule(int x, int y, int z, int delayTicks)
        {
            if (delayTicks <= 0)
            {
                return;
            }

            var key = ChunkManager.GetChunkKeyForWorldPosition(x, y, z);
            if (!_pending.TryGetValue(key, out var bucket))
            {
                bucket = new Dictionary<(int, int, int), int>();
                _pending[key] = bucket;
            }

            int due = _tick + delayTicks;
            if (bucket.TryGetValue((x, y, z), out var existing) && existing <= due)
            {
                return; // already scheduled for an earlier-or-equal tick
            }

            bucket[(x, y, z)] = due;
            _queue.Enqueue((due, x, y, z), due);
        }

        /// <summary>Replace any pending timer for a cell. Used by effects whose timer restarts
        /// after reactivation, such as a recharged shimmerrock battery.</summary>
        public void Reschedule(int x, int y, int z, int delayTicks)
        {
            if (delayTicks <= 0) return;
            var key = ChunkManager.GetChunkKeyForWorldPosition(x, y, z);
            if (!_pending.TryGetValue(key, out var bucket))
            {
                bucket = new Dictionary<(int, int, int), int>();
                _pending[key] = bucket;
            }

            int due = _tick + delayTicks;
            bucket[(x, y, z)] = due;
            _queue.Enqueue((due, x, y, z), due);
        }

        /// <summary>Cancel a cell's pending tick. Any stale heap node is ignored when it reaches
        /// the front of the queue.</summary>
        public void Cancel(int x, int y, int z)
        {
            var key = ChunkManager.GetChunkKeyForWorldPosition(x, y, z);
            if (_pending.TryGetValue(key, out var bucket))
            {
                bucket.Remove((x, y, z));
                if (bucket.Count == 0) _pending.Remove(key);
            }
        }

        /// <summary>Wake nearby water + gravity + grass + saplings + lava after any world change (block placed/removed).</summary>
        public void OnBlockChanged(int x, int y, int z)
        {
            NotifyBlockChanged(x, y, z);
            _bluestoneBattery.OnBlockChanged(x, y, z);
            // Water/lava contact is settled here too, so placing one fluid against the other reacts
            // on the spot rather than on the next scheduled tick.
            _interaction.Resolve(x, y, z);
        }

        public readonly record struct PendingSnapshot(int X, int Y, int Z, int DueTick);

        /// <summary>Snapshot of all pending scheduled ticks, for saving.</summary>
        public IReadOnlyList<PendingSnapshot> ExportPending()
        {
            var list = new List<PendingSnapshot>(_pending.Count);
            foreach (var bucket in _pending.Values)
            {
                foreach (var kv in bucket)
                    list.Add(new PendingSnapshot(kv.Key.x, kv.Key.y, kv.Key.z, kv.Value));
            }
            return list;
        }

        /// <summary>Restore a saved schedule. Entries whose due tick already passed fire on
        /// the next simulation tick.</summary>
        public void ImportPending(int currentTick, IEnumerable<PendingSnapshot> entries)
        {
            _pending.Clear();
            _queue.Clear();
            _tick = Math.Max(0, currentTick);
            _accumulator = 0.0;

            if (entries == null) return;
            foreach (var entry in entries)
            {
                if (entry.DueTick < 0) continue;
                var key = ChunkManager.GetChunkKeyForWorldPosition(entry.X, entry.Y, entry.Z);
                if (!_pending.TryGetValue(key, out var bucket))
                {
                    bucket = new Dictionary<(int x, int y, int z), int>();
                    _pending[key] = bucket;
                }

                var cell = (entry.X, entry.Y, entry.Z);
                if (bucket.TryGetValue(cell, out int existing) && existing <= entry.DueTick)
                    continue;
                bucket[cell] = entry.DueTick;
                _queue.Enqueue((entry.DueTick, entry.X, entry.Y, entry.Z), entry.DueTick);
            }
        }

        /// <summary>
        /// Wakes the per-block simulations around a cell WITHOUT re-running fluid contact. Used by
        /// the interaction after it converts a cell: the spectators still need to re-evaluate, but
        /// re-entering contact resolution from inside a conversion would recurse.
        /// </summary>
        public void NotifyBlockChanged(int x, int y, int z)
        {
            _fluid.OnBlockChanged(x, y, z);
            _lava.OnBlockChanged(x, y, z);
            _gravity.OnBlockChanged(x, y, z);
            _grass.OnBlockChanged(x, y, z);
            _sapling.OnBlockChanged(x, y, z);
        }

        /// <summary>Advance the simulation using real frame time, firing fixed 20 TPS tick steps.</summary>
        public void Tick(float deltaSeconds)
        {
            _gravity.UpdateFalling(deltaSeconds);
            _accumulator += deltaSeconds;
            if (_accumulator < TickIntervalSeconds)
            {
                return;
            }

            _accumulator = Math.Min(_accumulator, 1.0); // don't spiral after a long hitch
            int steps = 0;
            while (_accumulator >= TickIntervalSeconds && steps < 10)
            {
                TickOnce();
                _accumulator -= TickIntervalSeconds;
                steps++;
            }
        }

        private void TickOnce()
        {
            _tick++;

            // Pop only entries whose due tick has arrived; the heap's min-key means the scan is
            // bounded by the actually-due work, not the whole schedule.
            int processed = 0;
            while (processed < MaxUpdatesPerTick && _queue.TryPeek(out var item, out var priority) && priority <= _tick)
            {
                _queue.Dequeue();

                var key = ChunkManager.GetChunkKeyForWorldPosition(item.x, item.y, item.z);
                if (!_pending.TryGetValue(key, out var bucket)
                    || !bucket.TryGetValue((item.x, item.y, item.z), out int scheduledDue)
                    || scheduledDue != item.due
                    || !bucket.Remove((item.x, item.y, item.z)))
                {
                    continue; // superseded by a later re-schedule; nothing to tick
                }

                // Water/lava contact first: a cell that is about to be set (or about to flow into
                // the other fluid) resolves its reaction before any flow runs, which is what keeps
                // the two liquids from ever overwriting each other.
                _interaction.TryReact(item.x, item.y, item.z);

                _gravity.TickBlock(item.x, item.y, item.z);
                _fluid.TickBlock(item.x, item.y, item.z);
                _lava.TickBlock(item.x, item.y, item.z);
                _grass.TickBlock(item.x, item.y, item.z);
                _sapling.TickBlock(item.x, item.y, item.z);
                _bluestoneBattery.TickBlock(item.x, item.y, item.z);
                processed++;

                // Drop the bucket once empty so _pending never grows with dead chunks.
                if (bucket.Count == 0)
                {
                    _pending.Remove(key);
                }
            }

            if (processed > 0)
            {
                _meshScheduler.Update();
            }
        }
    }
}
