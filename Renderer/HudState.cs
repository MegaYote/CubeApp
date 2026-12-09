using System.Collections.Generic;

namespace Cubuild.Renderer
{
    /// <summary>
    /// A block being mined by a zombie. The renderer draws a shrink-cube overlay for each one,
    /// identical to the player's mining animation.
    /// </summary>
    public struct ZombieMiningTarget
    {
        public int X, Y, Z;
        public int BlockId;
        public float Progress; // 0..1
    }

    /// <summary>
    /// One drawn coupling between two linked carts: the two world-space points the beam connects
    /// (each already trimmed to the visible gap between the cart bodies). Filled per frame from the
    /// world's cart links and drawn as a thin solid box.
    /// </summary>
    public struct LinkBeam
    {
        public Cubuild.Point3D A;
        public Cubuild.Point3D B;
        public LinkBeam(Cubuild.Point3D a, Cubuild.Point3D b) { A = a; B = b; }
    }

    /// <summary>
    /// Plain data describing what the HUD overlay should currently display.
    /// Populated by Program each tick and consumed by VeldridRenderer's ImGui pass.
    /// This replaces the old GDI+-based DrawHotbar/DrawCrosshair/DrawSelectedBlockLabel overlay.
    /// </summary>
    public struct HudState
    {
        public bool ShowDebug;
        /// <summary>True while single-player simulation is running at 6x speed.</summary>
        public bool FastForwardActive;
        public bool InventoryOpen;
        /// <summary>Workbench crafting menu open (right-click a workbench block).</summary>
        public bool CraftingOpen;
        /// <summary>Kiln/furnace screen open (right-click a kiln or forge).</summary>
        public bool SmeltOpen;
        /// <summary>Ore-cart cargo inventory is open.</summary>
        public bool OreCartOpen;
        /// <summary>Eight ore-cart cargo slots, valid while OreCartOpen.</summary>
        public IReadOnlyList<InventorySlot> OreCartSlots;
        /// <summary>Kiln input stack (item waiting to smelt).</summary>
        public (int ItemId, int Count)? SmeltInput;
        /// <summary>Kiln fuel stack.</summary>
        public (int ItemId, int Count)? SmeltFuel;
        /// <summary>Kiln output stack.</summary>
        public (int ItemId, int Count)? SmeltOutput;
        /// <summary>Kiln smelt progress, 0..1.</summary>
        public float SmeltProgress;
        /// <summary>Kiln fuel burn progress, 0..1 (for the flame gauge).</summary>
        public float SmeltBurnProgress;
        /// <summary>Preview of what the kiln input will produce (null = it can't smelt).</summary>
        public int SmeltOutputPreview;
        /// <summary>Why the last kiln click was rejected, or empty.</summary>
        public string SmeltStatus;
        public bool BiomeMenuOpen;
        public bool HandEditorOpen;
        /// <summary>Command input overlay; captures keyboard and suppresses gameplay input.</summary>
        public bool ChatOpen;
        /// <summary>True on the first frame after opening, so that the opening Enter is not submitted.</summary>
        public bool ChatJustOpened;
        public string ChatResult;
        public bool ChatResultIsError;
        public bool NoclipMode;
        public bool CreativeFlightMode;
        public bool Fullbright;
        /// <summary>Current world name for the F3 diagnostics overlay.</summary>
        public string WorldName;
        /// <summary>Bounded world/renderer chunk diagnostics captured for the F3 overlay.</summary>
        public ChunkDiagnosticsSnapshot? ChunkDiagnostics;
        /// <summary>Day/night clock (world ticks). Used by the renderer to dim sky + world light.</summary>
        public long WorldTime;
        /// <summary>Shared menu state (screen + create-world form + button flags).</summary>
        public MenuState Menu;
        public float Fps;
        public float UpdateMs;
        public float MeshMs;
        public float UploadMs;
        public float RenderMs;
        public float EntityMs;     // time spent in entity/mob AI updates
        public int EntityCount;    // number of active mobs
        public string MobDiagnostics;
        public string FacingText;
        public string SelectedBlockText;
        public string RenderDistanceText;
        public int SelectedSlot;
        public int WorldSeed;
        public string BiomeText;
        /// <summary>Current per-slot hotbar contents (block ids); may differ from the default list
        /// once the player drops inventory picks into slots.</summary>
        public IReadOnlyList<int> Hotbar;

        /// <summary>Which mode the world is in (Creative = sandbox, Survival = resource loop).</summary>
        public GameMode Mode;
        /// <summary>True when the camera is behind the player (F5 third-person).</summary>
        public bool ThirdPerson;
        /// <summary>Survival bag slots (40-slot grid). Empty/ignored in creative.</summary>
        public IReadOnlyList<InventorySlot> BagSlots;
        /// <summary>Per-hotbar-slot counts (parallel to the hotbar block ids).</summary>
        public IReadOnlyList<int> HotbarCounts;
        /// <summary>Per-hotbar-slot durability damage for unstackable tools.</summary>
        public IReadOnlyList<int> HotbarDamage;
        /// <summary>The stack riding the cursor while the inventory is open (survival drag/drop).</summary>
        public (int ItemId, int Count)? HeldStack;
        public int HeldDurability;

/// <summary>Workbench crafting grid, row-major 3x3 (9 slots). Empty/ignored unless CraftingOpen.</summary>
    public IReadOnlyList<(int ItemId, int Count)> CraftingSlots;
    /// <summary>Active crafting box: 2 in the pack's E-menu, 3 at a table.</summary>
    public int CraftingGridSize;
    /// <summary>Which table block opened the menu (0 = none); selects the panel art.</summary>
    public int CraftingTableId;
        /// <summary>Live crafting result for the current grid (null = no recipe).</summary>
        public (int ItemId, int Count)? CraftingResult;
        /// <summary>Why the last crafting action was refused, or empty.</summary>
        public string CraftingStatus;
        /// <summary>True for a world using the Classic Minecraft-faithful data pack.</summary>
        public bool IsMinecraftMode;
        /// <summary>New world progression where crafting is available only at physical workbenches.</summary>
        public bool FrontierProgression;
        /// <summary>Enables the more costly staged mirror-reflection shader.</summary>
        public bool FancyReflections;
        /// <summary>When true, the Disco Block is drawn with its 16x16 pixel filter.</summary>
        public bool AdvancedDiscoMechanics;
        /// <summary>Debug text for the sapling being looked at (F3), or empty.</summary>
        public string SaplingGrowthText;

        /// <summary>Player health 0..10, drives the healthbar heart slice (10 = full heart).</summary>
        public int PlayerHealth;
        /// <summary>Encumbrance level from carried ore (0 = unencumbered, 3 = can't swim).</summary>
        public int WeightLevel;
        /// <summary>Total carried weight in units (8 units = one encumbrance level).</summary>
        public int CarriedWeightUnits;
        /// <summary>How the player last died (for the respawn screen message).</summary>
        public DeathCause DeathCause;

        /// <summary>
        /// Four world-space corners of the targeted block face, or null if nothing is currently
        /// targeted. The renderer draws these as a depth-tested 3D quad so the highlight is
        /// occluded per-pixel by any block in front of it (matching the rest of the scene),
        /// instead of always painting over everything as a 2D overlay would.
        /// </summary>
        public Cubuild.Point3D[]? HighlightWorldQuad;

        /// <summary>Immutable per-frame snapshot of the authoritative Steve shelter blueprint.</summary>
        public IReadOnlyList<Cubuild.BuildGhostCell> BuildGhostCells;
        /// <summary>Normal-play construction status (empty when no authoritative Steve is active).</summary>
        public string SteveBuilderStatus;
        /// <summary>Transient, design-neutral per-Steve performance diagnostics (F3 only).</summary>
        public IReadOnlyList<string> SteveAIDiagnostics;

        /// <summary>
        /// Coupling beams between linked carts (null/empty when nothing is coupled). The renderer
        /// draws each as a thin solid box. This is a reference to a reused list owned by Program, so
        /// assigning it into this (struct) state every frame copies only the reference.
        /// </summary>
        public List<LinkBeam>? LinkBeams;

        /// <summary>
        /// Player's current world position for the debug overlay.
        /// </summary>
        public double PlayerX;
        public double PlayerY;
        public double PlayerZ;

        /// <summary>
        /// Player's current chunk coordinates for rendering chunk borders when debug is enabled.
        /// </summary>
        public int PlayerChunkX;
        public int PlayerChunkZ;
        public int RenderDistance;

        /// <summary>Networking status line shown in the debug overlay (e.g. "Hosting :26065" or
        /// "Joined host"). Empty = no session.</summary>
        public string NetStatus;

        /// <summary>Multiplayer error to display on the multiplayer menu (e.g. failed join).
        /// Empty = no error.</summary>
        public string MultiplayerError;

        /// <summary>0..1 mining progress on the highlighted block (0 = not mining). The renderer
        /// darkens the block-highlight quad as the player mines it, like Cubuild's crack overlay.</summary>
        public float MiningProgress;
        /// <summary>Remaining seconds of the first-person hand's place-jab animation (set by
        /// Program when a block placement succeeds).</summary>
        public float HandPoke;
        /// <summary>Remaining seconds of the first-person hand's one-shot punch/swing animation
        /// (set by Program when the player attacks a mob or punches the air).</summary>
        public float HandSwing;
        /// <summary>Increments for every new punch so a fresh click can restart an active swing.</summary>
        public int HandSwingSerial;

        /// <summary>Remaining seconds of the "World saved" toast (set when a save completes,
        /// manual or autosave). 0 = not showing.</summary>
        public float SaveToast;
        /// <summary>Optional world-transition status/error toast.</summary>
        public float StatusToastTimer;
        public string? StatusToast;

        /// <summary>Remaining seconds of the "older terrain generation" warning (set when a
        /// world stamped with an older generation version loads). 0 = not showing.</summary>
        public float GenWarning;
        /// <summary>Generation version of the loaded save vs. the current build (debug overlay;
        /// shows whether unexplored terrain can regenerate differently).</summary>
        public int WorldGenSaved;
        public int WorldGenCurrent;

        /// <summary>World position + block id of the block currently being mined (for the
        /// shrinking-block overlay). Only valid while MiningProgress > 0.</summary>
        public Cubuild.Point3D MiningBlockPos;
        public int MiningBlockId;

        /// <summary>
        /// Face normal of the block currently being mined (from TryPickBlock). The shrinking cube
        /// anchors to this face: instead of collapsing toward the cell center it collapses toward
        /// the block behind the looked-at face. Zero when no face is targeted.
        /// </summary>
        public Point3D MiningBlockNormal;

        public static HudState Empty => new HudState
        {
            ShowDebug = false,
            InventoryOpen = false,
            CraftingOpen = false,
            OreCartOpen = false,
            BiomeMenuOpen = false,
            HandEditorOpen = false,
            ChatOpen = false,
            ChatJustOpened = false,
            ChatResult = string.Empty,
            ChatResultIsError = false,
            NoclipMode = false,
            CreativeFlightMode = false,
            Fullbright = false,
            WorldName = string.Empty,
            ChunkDiagnostics = null,
            Menu = new MenuState(),
            Fps = 0f,
            UpdateMs = 0f,
            MeshMs = 0f,
            UploadMs = 0f,
            RenderMs = 0f,
            EntityMs = 0f,
            EntityCount = 0,
            MobDiagnostics = string.Empty,
            FacingText = string.Empty,
            SelectedBlockText = string.Empty,
            RenderDistanceText = string.Empty,
            SelectedSlot = 0,
            WorldSeed = 0,
            BiomeText = string.Empty,
            Hotbar = Array.Empty<int>(),
            Mode = GameMode.Creative,
            BagSlots = Array.Empty<InventorySlot>(),
            HotbarCounts = Array.Empty<int>(),
            HotbarDamage = Array.Empty<int>(),
            HeldStack = null,
            HeldDurability = 0,
            OreCartSlots = System.Array.Empty<InventorySlot>(),
            CraftingSlots = Array.Empty<(int ItemId, int Count)>(),
    CraftingGridSize = 2,
            CraftingResult = null,
            CraftingStatus = string.Empty,
            IsMinecraftMode = false,
            FrontierProgression = false,
            SaplingGrowthText = string.Empty,
            PlayerHealth = 20,
            WeightLevel = 0,
            CarriedWeightUnits = 0,
            DeathCause = DeathCause.Unknown,
            HighlightWorldQuad = null,
            BuildGhostCells = System.Array.Empty<Cubuild.BuildGhostCell>(),
            SteveBuilderStatus = string.Empty,
            SteveAIDiagnostics = Array.Empty<string>(),
            LinkBeams = null,
            PlayerChunkX = 0,
            PlayerChunkZ = 0,
            RenderDistance = 0,
            NetStatus = string.Empty,
            MultiplayerError = string.Empty,
            MiningProgress = 0f,
            HandPoke = 0f,
            HandSwing = 0f,
            HandSwingSerial = 0,
            MiningBlockPos = Cubuild.Point3D.Zero,
            MiningBlockId = 0,
            MiningBlockNormal = new Point3D(0, 0, 0),
            SaveToast = 0f,
            StatusToastTimer = 0f,
            StatusToast = string.Empty,
            GenWarning = 0f,
            WorldGenSaved = 0,
            WorldGenCurrent = 0,
        };

        /// <summary>Blocks being mined by zombies this frame — each gets a shrink-cube overlay.</summary>
        public List<ZombieMiningTarget>? ZombieMiningTargets;
    }
}
