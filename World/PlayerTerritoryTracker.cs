using System;
using System.Collections.Generic;

namespace Cubuild
{
    /// <summary>
    /// INTERNAL TRACKER — not gameplay, not UI, not read by anything yet.
    ///
    /// Quietly accumulates how long the local player spends in each 16x16 chunk column. Once
    /// enough total time has passed, it finds the most-visited chunk, takes the contiguous
    /// cluster of chunks around it that were also visited, averages the cluster (weighted by
    /// time), and marks a circular territory around that centre.
    ///
    /// No events are raised and no other system reads this. It exists as the foundation for
    /// the "Hold the Line" work; persistence can be added later without changing the shape of
    /// the tracker.
    /// </summary>
    public sealed class PlayerTerritoryTracker
    {
        // Cubuild's chunk columns are 16x16. Kept local so this file has no world dependencies
        // and can be unit-tested on its own.
        public const int ChunkSize = 16;

        /// <summary>Total tracked play time before a territory can be established.</summary>
        public const double MinTotalSeconds = 15.0 * 60.0;

        /// <summary>The most-visited chunk must have at least this much time.</summary>
        public const double MinBestChunkSeconds = 3.0 * 60.0;

        /// <summary>A neighbouring chunk joins the home cluster when it has at least this
        /// fraction of the best chunk's time.</summary>
        public const double ClusterTimeFraction = 0.15;

        /// <summary>A territory needs at least this many connected chunks.</summary>
        public const int MinClusterChunks = 3;

        /// <summary>Territory radius in chunks. 6 = 12-chunk diameter.</summary>
        public const int TerritoryRadiusChunks = 6;

        private readonly Dictionary<ChunkColumn, double> _timeByChunk = new();
        private readonly HashSet<ChunkColumn> _territory = new();
        private readonly List<ChunkColumn> _homeCluster = new();

        private ChunkColumn _bestChunk;
        private double _bestChunkSeconds;

        /// <summary>Total time observed through <see cref="Update"/>.</summary>
        public double TotalTrackedSeconds { get; private set; }

        /// <summary>True once a home territory has been established. Latches on.</summary>
        public bool HasTerritory { get; private set; }

        /// <summary>Centre chunk of the marked territory, when established.</summary>
        public ChunkColumn? TerritoryCenter { get; private set; }

        /// <summary>Every chunk column inside the marked territory.</summary>
        public IReadOnlyCollection<ChunkColumn> TerritoryChunks => _territory;

        /// <summary>The contiguous high-time cluster used to compute the centre.</summary>
        public IReadOnlyList<ChunkColumn> HomeCluster => _homeCluster;

        /// <summary>The single most-visited chunk and its accumulated time.</summary>
        public ChunkColumn? MostVisitedChunk => TotalTrackedSeconds > 0 ? _bestChunk : null;
        public double MostVisitedSeconds => _bestChunkSeconds;

        /// <summary>Snapshot of per-chunk time, for debugging/tools only.</summary>
        public IReadOnlyDictionary<ChunkColumn, double> TimeByChunk => _timeByChunk;

        public readonly record struct TimeSnapshot(ChunkColumn Chunk, double Seconds);

        public IReadOnlyList<TimeSnapshot> ExportTime()
        {
            var list = new List<TimeSnapshot>(_timeByChunk.Count);
            foreach (var kv in _timeByChunk)
                list.Add(new TimeSnapshot(kv.Key, kv.Value));
            return list;
        }

        /// <summary>Restore a saved tracker. Recomputes the most-visited chunk from the time
        /// map; an established territory is rebuilt from its saved centre.</summary>
        public void Import(double totalSeconds, bool hasTerritory, ChunkColumn? center,
            IEnumerable<TimeSnapshot> time)
        {
            Reset();
            TotalTrackedSeconds = Math.Max(0.0, totalSeconds);

            if (time != null)
            {
                foreach (var entry in time)
                {
                    if (entry.Seconds <= 0.0 || double.IsNaN(entry.Seconds) || double.IsInfinity(entry.Seconds))
                        continue;
                    _timeByChunk[entry.Chunk] = entry.Seconds;
                    if (entry.Seconds > _bestChunkSeconds)
                    {
                        _bestChunkSeconds = entry.Seconds;
                        _bestChunk = entry.Chunk;
                    }
                }
            }

            if (hasTerritory && center.HasValue)
            {
                MarkTerritory(center.Value.X, center.Value.Z);
                TerritoryCenter = center;
                HasTerritory = true;
            }
        }

        /// <summary>Call once per simulation tick with the player's world X/Z and delta time.
        /// Y is ignored: territory is a chunk-column concept.</summary>
        public void Update(double deltaSeconds, double worldX, double worldZ)
        {
            if (deltaSeconds <= 0.0 || double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds))
                return;
            if (double.IsNaN(worldX) || double.IsNaN(worldZ) ||
                double.IsInfinity(worldX) || double.IsInfinity(worldZ))
                return;

            var chunk = new ChunkColumn(
                (int)Math.Floor(worldX / ChunkSize),
                (int)Math.Floor(worldZ / ChunkSize));

            TotalTrackedSeconds += deltaSeconds;
            _timeByChunk.TryGetValue(chunk, out double existing);
            double updated = existing + deltaSeconds;
            _timeByChunk[chunk] = updated;

            if (updated > _bestChunkSeconds)
            {
                _bestChunkSeconds = updated;
                _bestChunk = chunk;
            }

            if (!HasTerritory && TotalTrackedSeconds >= MinTotalSeconds)
                TryEstablishTerritory();
        }

        /// <summary>True when the given chunk column is inside the marked territory. Always
        /// false before a territory is established.</summary>
        public bool Contains(ChunkColumn chunk) => HasTerritory && _territory.Contains(chunk);

        /// <summary>Convenience world-position check (X/Z only).</summary>
        public bool ContainsWorldPosition(double worldX, double worldZ)
            => Contains(new ChunkColumn(
                (int)Math.Floor(worldX / ChunkSize),
                (int)Math.Floor(worldZ / ChunkSize)));

        /// <summary>Clears everything. Intended for tests/debug tools, not gameplay.</summary>
        public void Reset()
        {
            _timeByChunk.Clear();
            _territory.Clear();
            _homeCluster.Clear();
            _bestChunk = default;
            _bestChunkSeconds = 0.0;
            TotalTrackedSeconds = 0.0;
            HasTerritory = false;
            TerritoryCenter = null;
        }

        private void TryEstablishTerritory()
        {
            if (_bestChunkSeconds < MinBestChunkSeconds)
                return;

            // Flood-fill the contiguous cluster of chunks that the player actually uses.
            // Chunks below the threshold stop the flood, so a single far-away overnight trip
            // can't drag the home centre across the map.
            double threshold = _bestChunkSeconds * ClusterTimeFraction;
            var cluster = new List<ChunkColumn>();
            var visited = new HashSet<ChunkColumn>();
            var queue = new Queue<ChunkColumn>();

            visited.Add(_bestChunk);
            queue.Enqueue(_bestChunk);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!_timeByChunk.TryGetValue(current, out double time) || time < threshold)
                    continue;

                cluster.Add(current);

                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dz == 0) continue;
                        var neighbour = new ChunkColumn(current.X + dx, current.Z + dz);
                        if (!visited.Add(neighbour)) continue;
                        if (_timeByChunk.TryGetValue(neighbour, out double neighbourTime) &&
                            neighbourTime >= threshold)
                        {
                            queue.Enqueue(neighbour);
                        }
                    }
                }
            }

            if (cluster.Count < MinClusterChunks)
                return;

            // Weighted average of the home cluster's chunk coordinates.
            double sumX = 0.0, sumZ = 0.0, sumWeight = 0.0;
            foreach (var chunk in cluster)
            {
                double weight = _timeByChunk[chunk];
                sumX += chunk.X * weight;
                sumZ += chunk.Z * weight;
                sumWeight += weight;
            }
            if (sumWeight <= 0.0)
                return;

            int centerX = (int)Math.Round(sumX / sumWeight);
            int centerZ = (int)Math.Round(sumZ / sumWeight);

            MarkTerritory(centerX, centerZ);

            _homeCluster.Clear();
            _homeCluster.AddRange(cluster);

            TerritoryCenter = new ChunkColumn(centerX, centerZ);
            HasTerritory = true;
        }

        private void MarkTerritory(int centerX, int centerZ)
        {
            _territory.Clear();
            for (int dz = -TerritoryRadiusChunks; dz <= TerritoryRadiusChunks; dz++)
            {
                for (int dx = -TerritoryRadiusChunks; dx <= TerritoryRadiusChunks; dx++)
                {
                    // Circular territory, 12 chunks across.
                    if (dx * dx + dz * dz > TerritoryRadiusChunks * TerritoryRadiusChunks)
                        continue;
                    _territory.Add(new ChunkColumn(centerX + dx, centerZ + dz));
                }
            }
        }
    }
}
