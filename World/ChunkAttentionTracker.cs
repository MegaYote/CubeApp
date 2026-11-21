using System;
using System.Collections.Generic;

namespace Cubuild
{
    /// <summary>
    /// INTERNAL TRACKER — no gameplay reads this yet.
    ///
    /// Per-chunk-column "attention" heat. Player presence trickles heat into the chunk they're
    /// standing in; block edits add a burst. Heat decays exponentially with a 10-minute half-life,
    /// so the map remembers where activity happened recently without growing forever.
    ///
    /// This is the raw material for future "the world notices your base" systems: raid targeting,
    /// mob pressure, Steve reactions, etc.
    /// </summary>
    public sealed class ChunkAttentionTracker
    {
        public const int ChunkSize = 16;

        /// <summary>Heat halves every 10 minutes of tracked play.</summary>
        public const double HalfLifeSeconds = 10.0 * 60.0;

        /// <summary>Heat added per second of player presence.</summary>
        public const double PresencePerSecond = 1.0;

        /// <summary>Heat added by one block edit (mine/place/use).</summary>
        public const double EditHeat = 4.0;

        public const double MaxScore = 10000.0;
        private const double PruneThreshold = 0.05;
        private const double PruneIntervalSeconds = 60.0;

        private struct Entry
        {
            public double Score;
            public double LastUpdate;
        }

        private readonly Dictionary<ChunkColumn, Entry> _chunks = new();
        private double _now;
        private double _nextPrune;

        public double TotalSeconds => _now;
        public int TrackedChunkCount => _chunks.Count;

        /// <summary>Advance time and add presence heat for the current chunk when the player is
        /// alive. Always decays, even while dead or standing still.</summary>
        public void Update(double deltaSeconds, double worldX, double worldZ, bool playerPresent)
        {
            if (deltaSeconds <= 0.0 || double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds))
                return;

            _now += deltaSeconds;

            if (playerPresent && !double.IsNaN(worldX) && !double.IsNaN(worldZ) &&
                !double.IsInfinity(worldX) && !double.IsInfinity(worldZ))
            {
                AddActivity(worldX, worldZ, PresencePerSecond * deltaSeconds);
            }

            if (_now >= _nextPrune)
            {
                Prune();
                _nextPrune = _now + PruneIntervalSeconds;
            }
        }

        /// <summary>Add heat at a world position (chunk column).</summary>
        public void AddActivity(double worldX, double worldZ, double amount)
        {
            if (amount <= 0.0 || double.IsNaN(amount) || double.IsInfinity(amount))
                return;

            var chunk = ChunkFor(worldX, worldZ);
            double current = ScoreAt(chunk);
            _chunks[chunk] = new Entry
            {
                Score = Math.Min(MaxScore, current + amount),
                LastUpdate = _now,
            };
        }

        /// <summary>Add a block-edit burst at a world position.</summary>
        public void AddEdit(double worldX, double worldZ) => AddActivity(worldX, worldZ, EditHeat);

        /// <summary>Current decayed heat in a chunk column.</summary>
        public double ScoreAt(ChunkColumn chunk)
        {
            if (!_chunks.TryGetValue(chunk, out var entry))
                return 0.0;

            double elapsed = Math.Max(0.0, _now - entry.LastUpdate);
            return entry.Score * Math.Exp(-elapsed / HalfLifeSeconds * Math.Log(2.0));
        }

        public double ScoreAtWorld(double worldX, double worldZ) => ScoreAt(ChunkFor(worldX, worldZ));

        /// <summary>Hottest chunks first, using their decayed scores.</summary>
        public IReadOnlyList<(ChunkColumn Chunk, double Score)> HottestChunks(int max = 32)
        {
            var list = new List<(ChunkColumn, double)>(_chunks.Count);
            foreach (var chunk in _chunks.Keys)
            {
                double score = ScoreAt(chunk);
                if (score > 0.0) list.Add((chunk, score));
            }
            list.Sort((a, b) => b.Item2.CompareTo(a.Item2));
            if (max > 0 && list.Count > max) list.RemoveRange(max, list.Count - max);
            return list;
        }

        public readonly record struct EntrySnapshot(ChunkColumn Chunk, double Score, double LastUpdate);

        public IReadOnlyList<EntrySnapshot> ExportEntries()
        {
            var list = new List<EntrySnapshot>(_chunks.Count);
            foreach (var kv in _chunks)
                list.Add(new EntrySnapshot(kv.Key, kv.Value.Score, kv.Value.LastUpdate));
            return list;
        }

        public void Import(double now, IEnumerable<EntrySnapshot> entries)
        {
            Reset();
            _now = Math.Max(0.0, now);
            _nextPrune = _now + PruneIntervalSeconds;

            if (entries == null) return;
            foreach (var entry in entries)
            {
                if (entry.Score <= 0.0 || double.IsNaN(entry.Score) || double.IsInfinity(entry.Score))
                    continue;
                _chunks[entry.Chunk] = new Entry
                {
                    Score = Math.Min(MaxScore, entry.Score),
                    LastUpdate = Math.Clamp(entry.LastUpdate, 0.0, _now),
                };
            }
        }

        public void Reset()
        {
            _chunks.Clear();
            _now = 0.0;
            _nextPrune = 0.0;
        }

        private void Prune()
        {
            var dead = new List<ChunkColumn>();
            foreach (var chunk in _chunks.Keys)
            {
                if (ScoreAt(chunk) < PruneThreshold) dead.Add(chunk);
            }
            foreach (var chunk in dead) _chunks.Remove(chunk);
        }

        private static ChunkColumn ChunkFor(double worldX, double worldZ)
            => new((int)Math.Floor(worldX / ChunkSize), (int)Math.Floor(worldZ / ChunkSize));
    }
}
