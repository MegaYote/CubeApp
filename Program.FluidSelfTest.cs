using System;
using System.Numerics;

namespace Cubuild
{
    public sealed partial class Program
    {
        /// <summary>Headless lava-flow checks. Run with <c>--fluid-selftest</c>.</summary>
        private static void RunFluidSelfTest()
        {
            BlockRegistry.LoadDefault();
            ItemRegistry.LoadDefault();

            int lavaId = BlockRegistry.GetId("lava");
            int stoneId = BlockRegistry.GetId("stone");
            if (lavaId <= 0 || stoneId <= 0) throw new Exception("fluid selftest content IDs");

            var emptyInput = new TickInputState(false, false, false, false, false, false, false,
                false, false, Vector2.Zero, false, false, false);

            // ---- Scenario A: exposed lava source written raw (no OnBlockChanged), as generation does ----
            // The chunk is created (which enqueues it for the loaded-chunk fluid scan) and the
            // raw writes land before the first simulation step, exactly like a generated chunk.
            using (var world = new GameWorld(4242, "FluidSelfTestA", 1, 1))
            {
                const int x = 8, y = 80, z = 8;
                world.Chunks.GetOrCreateChunkForWorldPosition(x, y, z);
                bool setup = true;
                for (int dx = -3; dx <= 3; dx++)
                for (int dz = -3; dz <= 3; dz++)
                {
                    setup &= world.Chunks.TrySetBlockLoadedOnly(x + dx, y - 1, z + dz, stoneId, 0);
                    setup &= world.Chunks.TrySetBlockLoadedOnly(x + dx, y, z + dz, BlockRegistry.AirId, 0);
                    setup &= world.Chunks.TrySetBlockLoadedOnly(x + dx, y + 1, z + dz, BlockRegistry.AirId, 0);
                }
                // Cliff edge at dx=+3: no floor, so lava can also pour off the side.
                setup &= world.Chunks.TrySetBlockLoadedOnly(x + 3, y - 1, z, BlockRegistry.AirId, 0);
                setup &= world.Chunks.TrySetBlockLoadedOnly(x, y, z, lavaId, 0);
                if (!setup) throw new Exception("fluid selftest scenario A setup");

                for (int i = 0; i < 600; i++) world.StepSimulation(emptyInput, 0.05f);

                bool outletFlowed = world.Chunks.TryGetLoadedBlock(x + 1, y, z, out int outletId) && outletId == lavaId;
                bool edgeFlowed = world.Chunks.TryGetLoadedBlock(x + 3, y, z, out int edgeId) && edgeId == lavaId;
                bool belowEdgeFlowed = world.Chunks.TryGetLoadedBlock(x + 3, y - 1, z, out int belowId) && belowId == lavaId;
                Console.WriteLine($"FLUID-A outlet={outletFlowed} edge={edgeFlowed} belowEdge={belowEdgeFlowed}");
                if (!outletFlowed && !edgeFlowed && !belowEdgeFlowed)
                    throw new Exception("raw-placed exposed lava source did not flow (scenario A)");
                Console.WriteLine("PASS fluid scenario A: exposed lava source flows without a manual neighbour update");
            }

            // ---- Scenario B: spring geometry (source embedded in a cliff, air outlet with a drop) ----
            using (var world = new GameWorld(777, "FluidSelfTestB", 1, 1))
            {
                const int x = 16, y = 80, z = 8;
                world.Chunks.GetOrCreateChunk(ChunkManager.GroundLayer, 0, 0, 0);
                world.Chunks.GetOrCreateChunkForWorldPosition(x, y, z);
                bool setup = true;
                for (int dx = -2; dx <= 2; dx++)
                for (int dy = -5; dy <= 1; dy++)
                for (int dz = -2; dz <= 2; dz++)
                    setup &= world.Chunks.TrySetBlockLoadedOnly(x + dx, y + dy, z + dz, stoneId, 0);
                // Outlet beside the source with a clear three-block drop below it.
                setup &= world.Chunks.TrySetBlockLoadedOnly(x + 1, y, z, BlockRegistry.AirId, 0);
                setup &= world.Chunks.TrySetBlockLoadedOnly(x + 1, y - 1, z, BlockRegistry.AirId, 0);
                setup &= world.Chunks.TrySetBlockLoadedOnly(x + 1, y - 2, z, BlockRegistry.AirId, 0);
                setup &= world.Chunks.TrySetBlockLoadedOnly(x + 1, y - 3, z, BlockRegistry.AirId, 0);
                setup &= world.Chunks.TrySetBlockLoadedOnly(x, y, z, lavaId, 0);
                if (!setup) throw new Exception("fluid selftest scenario B setup");

                for (int i = 0; i < 600; i++) world.StepSimulation(emptyInput, 0.05f);

                bool outletFlowed = world.Chunks.TryGetLoadedBlock(x + 1, y, z, out int outletId) && outletId == lavaId;
                bool dropFlowed = world.Chunks.TryGetLoadedBlock(x + 1, y - 1, z, out int dropId) && dropId == lavaId;
                bool floorFlowed = world.Chunks.TryGetLoadedBlock(x + 1, y - 3, z, out int floorId) && floorId == lavaId;
                Console.WriteLine($"FLUID-B outlet={outletFlowed} drop={dropFlowed} floor={floorFlowed}");
                if (!outletFlowed && !dropFlowed && !floorFlowed)
                    throw new Exception("spring-geometry lava source did not flow (scenario B)");
                Console.WriteLine("PASS fluid scenario B: spring lava flows out of the outlet and down the drop");
            }
        }
    }
}
