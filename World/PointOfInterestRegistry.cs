using System;
using System.Collections.Generic;

namespace Cubuild
{
    public enum PoiKind
    {
        Workbench,
        CarpenterBench,
        MasonBench,
        Kiln,
        Forge,
        Door,
        Torch,
        Shimmerrock,
    }

    public readonly record struct PointOfInterest(PoiKind Kind, int X, int Y, int Z)
    {
        public ChunkColumn Chunk => new(
            (int)Math.Floor(X / (double)ChunkAttentionTracker.ChunkSize),
            (int)Math.Floor(Z / (double)ChunkAttentionTracker.ChunkSize));
    }

    /// <summary>
    /// INTERNAL REGISTRY — no gameplay reads this yet.
    ///
    /// Remembers where the player-relevant blocks were placed: workstations, kilns, forges,
    /// doors, torches and shimmerrock. Entries are added/removed from the BlockEdited stream,
    /// so Steve-built or gravity-moved blocks land here too. This is the memory layer future
    /// raids, settlers and "the world notices your base" systems will query.
    /// </summary>
    public sealed class PointOfInterestRegistry
    {
        private readonly Dictionary<(int X, int Y, int Z), PointOfInterest> _byPosition = new();
        private readonly Dictionary<ChunkColumn, List<PointOfInterest>> _byChunk = new();
        private readonly Dictionary<int, PoiKind> _kindByBlock = new();

        public int Count => _byPosition.Count;

        public IReadOnlyCollection<PointOfInterest> All => _byPosition.Values;

        public PointOfInterestRegistry()
        {
            Register("workbench", PoiKind.Workbench);
            Register("carpenters_workbench", PoiKind.CarpenterBench);
            Register("masons_workbench", PoiKind.MasonBench);
            Register("kiln", PoiKind.Kiln);
            Register("forge", PoiKind.Forge);
            Register("oak_door_bottom", PoiKind.Door);
            Register("oak_door_top", PoiKind.Door);
            Register("torch", PoiKind.Torch);
            Register("sap_torch", PoiKind.Torch);
            Register("shimmerrock", PoiKind.Shimmerrock);
        }

        /// <summary>Observe a block edit: blockId is the NEW block (0/air means removed).</summary>
        public void OnBlockChanged(int x, int y, int z, int blockId)
        {
            RemoveAt(x, y, z);

            if (!_kindByBlock.TryGetValue(blockId, out var kind))
                return;

            Add(new PointOfInterest(kind, x, y, z));
        }

        public void RemoveAt(int x, int y, int z)
        {
            if (!_byPosition.TryGetValue((x, y, z), out var existing))
                return;

            _byPosition.Remove((x, y, z));
            if (_byChunk.TryGetValue(existing.Chunk, out var list))
            {
                list.Remove(existing);
                if (list.Count == 0) _byChunk.Remove(existing.Chunk);
            }
        }

        public IReadOnlyList<PointOfInterest> InChunk(ChunkColumn chunk)
            => _byChunk.TryGetValue(chunk, out var list) ? list : Array.Empty<PointOfInterest>();

        /// <summary>All POIs within a horizontal world-space radius (Y ignored).</summary>
        public IEnumerable<PointOfInterest> Near(double worldX, double worldZ, double radius)
        {
            double r2 = radius * radius;
            foreach (var poi in _byPosition.Values)
            {
                double dx = poi.X + 0.5 - worldX;
                double dz = poi.Z + 0.5 - worldZ;
                if (dx * dx + dz * dz <= r2) yield return poi;
            }
        }

        public void Reset()
        {
            _byPosition.Clear();
            _byChunk.Clear();
        }

        public IReadOnlyList<PointOfInterest> Export()
            => new List<PointOfInterest>(_byPosition.Values);

        public void Import(IEnumerable<PointOfInterest> pois)
        {
            Reset();
            if (pois == null) return;
            foreach (var poi in pois)
            {
                if (!Enum.IsDefined(poi.Kind)) continue;
                Add(poi);
            }
        }

        private void Add(PointOfInterest poi)
        {
            _byPosition[(poi.X, poi.Y, poi.Z)] = poi;
            if (!_byChunk.TryGetValue(poi.Chunk, out var list))
            {
                list = new List<PointOfInterest>();
                _byChunk[poi.Chunk] = list;
            }
            list.Add(poi);
        }

        private void Register(string id, PoiKind kind)
        {
            int blockId = BlockRegistry.GetId(id);
            if (blockId > 0) _kindByBlock[blockId] = kind;
        }
    }
}
