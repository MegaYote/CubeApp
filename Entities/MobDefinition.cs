using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace Cubuild
{
    /// <summary>
    /// Defines a mob type that can be spawned. Mobs are auto-discovered from the MobEntities/ folder.
    /// Each subfolder should contain a .bbmodel (or .glb) file and a matching .png texture.
    /// </summary>
    public sealed class MobDefinition
    {
        public string Id { get; }
        public string DisplayName { get; }
        public string ModelPath { get; }
        public string TexturePath { get; }
        public float Width { get; }
        public float Height { get; }
        public int MaxHealth { get; }
        public float Speed { get; }
        public float Scale { get; }
        public float YawCorrection { get; }
        /// <summary>
        /// Vertical world-space nudge applied to the whole drawn model, in blocks. Models are
        /// authored with their origin at "ground"; if a Blockbench export puts that origin slightly
        /// off (the locomotive's body sits 1/8 of a block above its wheels' contact point) this
        /// drops the model back onto the rails without re-exporting the GLB.
        /// </summary>
        public float ModelYOffset { get; }
        public bool BurnsInDaylight { get; }
        public bool Hostile { get; }
        public int AttackDamage { get; }
        public float AggroRange { get; }
        public float AttackRange { get; }
        public float AttackCooldown { get; }

        public MobDefinition(string id, string displayName, string modelPath, string texturePath,
            float width = 0.68f, float height = 1.35f, int maxHealth = 10, float speed = 4f,
            float scale = 1.0f, float yawCorrection = MathF.PI / 2f, bool burnsInDaylight = false,
            bool hostile = false, int attackDamage = 5, float aggroRange = 24f,
            float attackRange = 1.5f, float attackCooldown = 1.0f, float modelYOffset = 0f)
        {
            Id = id;
            DisplayName = displayName;
            ModelPath = modelPath;
            TexturePath = texturePath;
            Width = width;
            Height = height;
            MaxHealth = maxHealth;
            Speed = speed;
            Scale = scale;
            YawCorrection = yawCorrection;
            ModelYOffset = modelYOffset;
            BurnsInDaylight = burnsInDaylight;
            Hostile = hostile;
            AttackDamage = attackDamage;
            AggroRange = aggroRange;
            AttackRange = attackRange;
            AttackCooldown = attackCooldown;
        }
    }

    /// <summary>
    /// Registry of all available mob types. Scans MobEntities/ for models automatically.
    /// </summary>
    public static class MobRegistry
    {
        private static readonly Dictionary<string, MobDefinition> _mobs = new();

        /// <summary>
        /// Call once at startup to discover mobs in the MobEntities/ folder.
        /// </summary>
        public static bool IsDiscovered { get; private set; }

        public static void DiscoverMobs(string baseDirectory)
        {
            _mobs.Clear();
            IsDiscovered = false;

            string entitiesDir = Path.Combine(baseDirectory, "MobEntities");
            if (!Directory.Exists(entitiesDir))
            {
                Console.WriteLine($"MobEntities directory not found: {entitiesDir}");
                return;
            }

            foreach (var subDir in Directory.GetDirectories(entitiesDir))
            {
                string dirName = Path.GetFileName(subDir);
                
                // Find a .glb or .bbmodel file. GLB is preferred - it carries the joint/animation
                // rig the renderer drives (a .bbmodel load is static). The folder-named file wins,
                // then fall back to any model in the folder (e.g. CoyoteMob/ containing coyote.glb)
                // so assets aren't silently skipped just because of a case/name mismatch.
                string modelPath = Path.Combine(subDir, $"{dirName.ToLowerInvariant()}.glb");
                if (!File.Exists(modelPath))
                    modelPath = Path.Combine(subDir, $"{dirName.ToLowerInvariant()}.bbmodel");
                if (!File.Exists(modelPath))
                {
                    string[] candidates = Directory.GetFiles(subDir, "*.glb", SearchOption.TopDirectoryOnly);
                    if (candidates.Length == 0)
                        candidates = Directory.GetFiles(subDir, "*.bbmodel", SearchOption.TopDirectoryOnly);
                    if (candidates.Length > 0)
                        modelPath = candidates[0];
                }
                if (!File.Exists(modelPath))
                    continue; // No model file found

                // Find a .png texture (folder-named first, then any texture in the folder)
                string texturePath = Path.Combine(subDir, $"{dirName}.png");
                if (!File.Exists(texturePath))
                {
                    string[] textures = Directory.GetFiles(subDir, "*.png", SearchOption.TopDirectoryOnly);
                    if (textures.Length > 0)
                        texturePath = textures[0];
                }
                if (!File.Exists(texturePath))
                    continue; // No texture found

                // Try to load JSON config (folder-named first, then any config in the folder -
                // e.g. CoyoteMob/coyote.json, matching the model/texture fallback rules).
                string configPath = Path.Combine(subDir, $"{dirName}.json");
                if (!File.Exists(configPath))
                {
                    string[] configs = Directory.GetFiles(subDir, "*.json", SearchOption.TopDirectoryOnly);
                    if (configs.Length > 0)
                        configPath = configs[0];
                }
                var def = LoadFromConfig(configPath, dirName, modelPath, texturePath);
                
                _mobs[def.Id] = def;
                Console.WriteLine($"Discovered mob: {def.DisplayName} ({def.ModelPath})");
            }
            EnsureHowlerPlaceholder();
            IsDiscovered = _mobs.Count > 0;
        }

        public static void Register(MobDefinition mob)
        {
            _mobs[mob.Id] = mob;
        }

        /// <summary>
        /// Registers the Howler's temporary generic appearance by reusing the zombie model and
        /// texture. This is deliberately not an art asset: replace its model/texture paths when
        /// the user-authored Howler assets are ready.
        /// </summary>
        public static void EnsureHowlerPlaceholder()
        {
            if (_mobs.ContainsKey("howler") || !_mobs.TryGetValue("zombie", out var zombie)) return;
            _mobs["howler"] = new MobDefinition(
                "howler", "Howler (placeholder: zombie model)", zombie.ModelPath, zombie.TexturePath,
                width: 0.78f, height: 2.0f, maxHealth: 24, speed: 1.65f,
                scale: zombie.Scale, yawCorrection: zombie.YawCorrection,
                burnsInDaylight: false, hostile: false, attackDamage: 0,
                aggroRange: 0f, attackRange: 0f, attackCooldown: 1f,
                modelYOffset: zombie.ModelYOffset);
        }

        public static MobDefinition? Get(string id)
        {
            return _mobs.TryGetValue(id, out var mob) ? mob : null;
        }

        public static IReadOnlyCollection<MobDefinition> All => _mobs.Values;

        private static MobDefinition LoadFromConfig(string configPath, string dirName, string modelPath, string texturePath)
        {
            // Defaults
            string id = dirName.ToLowerInvariant();
            string displayName = dirName;
            float width = 0.68f;
            float height = 1.35f;
            int maxHealth = 10;
            float speed = 4f;
            float scale = 1.0f;
            float yawCorrection = MathF.PI / 2f;
            float modelYOffset = 0f;
            bool burnsInDaylight = false;
            bool hostile = false;
            int attackDamage = 5;
            float aggroRange = 24f;
            float attackRange = 1.5f;
            float attackCooldown = 1.0f;

            // Override from JSON if present
            if (File.Exists(configPath))
            {
                try
                {
                    var json = File.ReadAllText(configPath);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("id", out var idProp))
                        id = idProp.GetString()?.ToLowerInvariant() ?? id;
                    if (root.TryGetProperty("displayName", out var nameProp))
                        displayName = nameProp.GetString() ?? dirName;
                    if (root.TryGetProperty("width", out var widthProp))
                        width = widthProp.GetSingle();
                    if (root.TryGetProperty("height", out var heightProp))
                        height = heightProp.GetSingle();
                    if (root.TryGetProperty("maxHealth", out var healthProp))
                        maxHealth = healthProp.GetInt32();
                    if (root.TryGetProperty("speed", out var speedProp))
                        speed = speedProp.GetSingle();
                    if (root.TryGetProperty("scale", out var scaleProp))
                        scale = scaleProp.GetSingle();
                    if (root.TryGetProperty("yawCorrection", out var yawProp))
                        yawCorrection = yawProp.GetSingle();
                    if (root.TryGetProperty("modelYOffset", out var yOffsetProp))
                        modelYOffset = yOffsetProp.GetSingle();
                    if (root.TryGetProperty("burnsInDaylight", out var burnProp))
                        burnsInDaylight = burnProp.GetBoolean();
                    if (root.TryGetProperty("hostile", out var hostileProp))
                        hostile = hostileProp.GetBoolean();
                    if (root.TryGetProperty("attackDamage", out var dmgProp))
                        attackDamage = dmgProp.GetInt32();
                    if (root.TryGetProperty("aggroRange", out var aggroProp))
                        aggroRange = aggroProp.GetSingle();
                    if (root.TryGetProperty("attackRange", out var rangeProp))
                        attackRange = rangeProp.GetSingle();
                    if (root.TryGetProperty("attackCooldown", out var cdProp))
                        attackCooldown = cdProp.GetSingle();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Warning: Failed to load config from {configPath}: {ex.Message}");
                }
            }

            return new MobDefinition(id, displayName, modelPath, texturePath, width, height, maxHealth, speed,
                scale, yawCorrection, burnsInDaylight, hostile, attackDamage, aggroRange, attackRange, attackCooldown,
                modelYOffset);
        }
    }
}
