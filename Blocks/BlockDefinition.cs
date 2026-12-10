using System;

namespace Cubuild
{
    /// <summary>
    /// A fully data-driven block definition loaded from blocks.json. A block is identified by a
    /// stable string id ("grass") and a numeric id (its index in the JSON; air is reserved 0 and
    /// is what the chunk's byte storage actually holds). Per-block flags drive collision, light
    /// propagation and meshing; face textures can either be a single "all" tile or overridden per
    /// top/bottom/side, so a future block can say "top grass, side dirt" without touching code.
    /// </summary>
    public sealed class BlockDefinition
    {
        public string Id { get; set; } = "";
        public int NumericId { get; set; }
        public string DisplayName { get; set; } = "";

        /// <summary>Default atlas tile used for any face without an explicit override.</summary>
        public TextureRect? AllTexture { get; set; }
        /// <summary>Optional override for the +Y face (top). Null falls back to AllTexture.</summary>
        public TextureRect? TopTexture { get; set; }
        /// <summary>Optional override for the -Y face (bottom). Null falls back to AllTexture.</summary>
        public TextureRect? BottomTexture { get; set; }
        /// <summary>Optional override for the four horizontal faces. Null falls back to AllTexture.</summary>
        public TextureRect? SideTexture { get; set; }

        /// <summary>Optional items.png atlas tile used when this id renders as a DROPPED item
        /// (flint, etc). Null = the drop shows AllTexture from the terrain atlas instead.</summary>
        public TextureRect? ItemTile { get; set; }
        /// <summary>True when texture coordinates address the isolated player-content atlas.</summary>
        public bool CustomAtlas { get; set; }
        /// <summary>True when faces use the prototype mirror material shader path.</summary>
        public bool Mirror { get; set; }
        /// <summary>True for the Disco Block: faces use the animated disco shader path (distinct
        /// from real reflective mirrors, which use the planar reflection pass).</summary>
        public bool Disco { get; set; }
        /// <summary>One of the runtime atlas pages: stock 0, custom 1..3.</summary>
        public int AtlasPage { get; set; }
        public TextureRect? EastTexture { get; set; }
        public TextureRect? WestTexture { get; set; }
        public TextureRect? SouthTexture { get; set; }
        public TextureRect? NorthTexture { get; set; }
        public int TopAtlasPage { get; set; }
        public int BottomAtlasPage { get; set; }
        public int SideAtlasPage { get; set; }
        public int EastAtlasPage { get; set; }
        public int WestAtlasPage { get; set; }
        public int SouthAtlasPage { get; set; }
        public int NorthAtlasPage { get; set; }

        /// <summary>Collides with mob/player AABBs. Air and true fluids are non-solid.</summary>
        public bool Solid { get; set; } = true;
        /// <summary>Blocks skylight flood-fill propagation. Non-opaque (water, glass, leaves) lets light through.</summary>
        public bool Opaque { get; set; } = true;
        /// <summary>Visually transparent: neighbours render their faces toward it, and two of the
        /// same transparent block don't render the internal face between them (no water|water faces).</summary>
        public bool Transparent { get; set; } = false;
        /// <summary>Vertex-color alpha used to make transparent tiles see-through when the atlas
        /// itself is opaque (the water tile has no alpha, so this tints it). 1.0 = fully opaque.</summary>
        public float Alpha { get; set; } = 1f;
        /// <summary>Mesh shape: "" (full cube), "cross" (two crossed billboard quads, like
        /// saplings/flowers), future "slab"/"torch"/"fire".</summary>
        public string Shape { get; set; } = "";
        /// <summary>Whether the block shows up in the E-menu inventory. Placement-only variants
        /// (like the auto-picked top slabs) set this false.</summary>
        public bool Inventory { get; set; } = true;
        /// <summary>Whether the player can PLACE this id in the world. Items (flint) and
        /// placement-only variants set this false so they can't be placed as a block.</summary>
        public bool Placeable { get; set; } = true;
        /// <summary>Per-pixel translucent (colored glass): the atlas texture's OWN alpha is used for
        /// blending per fragment instead of the block's uniform vColor.a. Regular glass uses the
        /// cutout pipeline (0.5 discard, no blend).</summary>
        public bool Translucent { get; set; } = false;
        /// <summary>Reserved for block-light emission (torches, glowstone). 0..15, currently unused.</summary>
        public int LightEmission { get; set; }
        /// <summary>Hotbar / debug swatch colour, an ImGui packed U32 (0xAABBGGRR, full alpha).</summary>
        public uint MapColor { get; set; }
        /// <summary>Falls when unsupported (sand, gravel, dirt, red clay): if the block below is
        /// removed or updated out from under it, it drops until it finds support.</summary>
        public bool Gravity { get; set; }

        /// <summary>Survival mining hardness (Cubuild C++ port): break time = BASE_BREAK_TIME *
        /// hardness. 1.0 = default; soft blocks (dirt/grass ~0.5-0.6) mine fast, stone ~4 takes a
        /// while, bedrocks are unbreakable.</summary>
        public float Hardness { get; set; } = 1f;

        /// <summary>Data-driven material class (rock, soil, wood, plant, misc, fluid, nothing).
        /// Empty means this definition predates material classes and may use legacy tool settings.</summary>
        public string Material { get; set; } = "";

        /// <summary>Drop behavior for a rock mined without a pickaxe: "self" or "nothing".</summary>
        public string WrongToolDrop { get; set; } = "";

        /// <summary>
        /// Which tool type mines this block more efficiently (e.g. "pickaxe", "axe", "shovel").
        /// Empty string = no tool preference (mines at base speed with anything). Configurable per
        /// block in blocks.json as <c>"toolType": "pickaxe"</c>.
        /// </summary>
        public string ToolType { get; set; } = "";

        /// <summary>
        /// Whether the matching tool is REQUIRED for this block to drop an item when broken.
        /// False (default) = it always drops; true = breaking without the right tool drops
        /// nothing. Configurable in blocks.json as <c>"toolRequired": true</c>; a separate
        /// <see cref="HarvestLevel"/> can set the minimum matching tier as well.
        /// </summary>
        public bool ToolRequired { get; set; } = false;

        /// <summary>Minimum matching tool level needed to harvest this block (0 = no tier gate).</summary>
        public int HarvestLevel { get; set; } = 0;

        /// <summary>Optional item id dropped when mined instead of the block's own item.</summary>
        public string DropItem { get; set; } = "";

        /// <summary>
        /// How many items a correct-tool break of this block drops. 0 = a single item.
        /// When the max is above the min the count is rolled at random, weighted toward the
        /// low end (see <see cref="DropRoll.WeightedCount"/>): ore drops 1-8 raw chunks.
        /// </summary>
        public int DropCountMin { get; set; } = 0;

        /// <summary>Upper bound of the random drop count. 0 = no range (a single drop).</summary>
        public int DropCountMax { get; set; } = 0;

        /// <summary>
        /// Carry weight of this block's ITEM, in weight units. Raw ore chunks weigh 1 and an
        /// ore block weighs 8, so a block of ore is worth exactly one encumbrance level.
        /// 0 = weightless (the default for every ordinary block).
        /// </summary>
        public int Weight { get; set; } = 0;

/// <summary>Whether zombies can path through this block by breaking it.</summary>
        public bool ZombieCanBreak { get; set; } = false;

        /// <summary>How quickly zombies can break through this block (Slow/Medium/Fast).</summary>
        public ZombieBreakSpeed ZombieBreakSpeed { get; set; } = ZombieBreakSpeed.Medium;

        // --- Door properties ---
        /// <summary>Which half of the door this block represents: "bottom" or "top".</summary>
        public string DoorHalf { get; set; } = "bottom";

        /// <summary>Which side the hinge is on: "left" or "right". Determines swing direction.</summary>
        public string DoorHinge { get; set; } = "left";

        /// <summary>Whether the door is currently open.</summary>
        public bool DoorOpen { get; set; } = false;

        /// <summary>Picks the atlas tile for a given face normal, honouring top/bottom/side overrides.</summary>
        public TextureRect FaceTexture(Point3D normal)
        {
            if (normal.Y > 0.5 && TopTexture.HasValue) return TopTexture.Value;
            if (normal.Y < -0.5 && BottomTexture.HasValue) return BottomTexture.Value;
            if (normal.X > 0.5 && EastTexture.HasValue) return EastTexture.Value;
            if (normal.X < -0.5 && WestTexture.HasValue) return WestTexture.Value;
            if (normal.Z > 0.5 && SouthTexture.HasValue) return SouthTexture.Value;
            if (normal.Z < -0.5 && NorthTexture.HasValue) return NorthTexture.Value;
            if ((Math.Abs(normal.X) > 0.5 || Math.Abs(normal.Z) > 0.5) && SideTexture.HasValue) return SideTexture.Value;
            return AllTexture ?? default;
        }

        public int FaceAtlasPage(Point3D normal)
        {
            if (normal.Y > 0.5 && TopTexture.HasValue) return TopAtlasPage;
            if (normal.Y < -0.5 && BottomTexture.HasValue) return BottomAtlasPage;
            if (normal.X > 0.5 && EastTexture.HasValue) return EastAtlasPage;
            if (normal.X < -0.5 && WestTexture.HasValue) return WestAtlasPage;
            if (normal.Z > 0.5 && SouthTexture.HasValue) return SouthAtlasPage;
            if (normal.Z < -0.5 && NorthTexture.HasValue) return NorthAtlasPage;
            if ((Math.Abs(normal.X) > 0.5 || Math.Abs(normal.Z) > 0.5) && SideTexture.HasValue) return SideAtlasPage;
            return AtlasPage;
        }
    }

    /// <summary>How fast zombies can break through a block.</summary>
    public enum ZombieBreakSpeed
    {
        Slow,
        Medium,
        Fast,
    }
}
