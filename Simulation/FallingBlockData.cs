namespace Cubuild
{
    /// <summary>
    /// Render data for one falling block (a gravity-simulated block). The block
    /// was removed from the world grid and is falling through the air; the renderer draws it as a
    /// 3D cube of the block's tiles using the world pipeline (so it depth-tests against terrain).
    /// </summary>
    public readonly struct FallingBlockData
    {
        public int BlockId { get; }
        /// <summary>Block metadata retained while this block is in flight.</summary>
        public byte Meta { get; }
        /// <summary>Bottom of the cube in world Y (the cube occupies Y..Y+1).</summary>
        public double X { get; }
        public double Y { get; }
        public double Z { get; }

        public FallingBlockData(int blockId, double x, double y, double z, byte meta = 0)
        {
            BlockId = blockId;
            Meta = meta;
            X = x;
            Y = y;
            Z = z;
        }
    }
}
