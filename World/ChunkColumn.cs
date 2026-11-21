namespace Cubuild
{
    /// <summary>2D chunk-column coordinate. Y is deliberately ignored for column-level memory
    /// (territory, attention, points of interest).</summary>
    public readonly record struct ChunkColumn(int X, int Z);
}
