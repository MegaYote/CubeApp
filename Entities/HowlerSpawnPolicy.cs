using System;

namespace Cubuild
{
    /// <summary>Shared rarity gates for natural Howler spawns.</summary>
    public static class HowlerSpawnPolicy
    {
        /// <summary>Two minutes of presence heat; one edit adds only 4 heat.</summary>
        public const double HotspotHeatThreshold = 120.0;

        /// <summary>Prevents immediate replacement after a spawn or completed scream.</summary>
        public const float GlobalCooldownSeconds = 300.0f;

        public static bool IsEstablishedHotspot(double heat) =>
            !double.IsNaN(heat) && !double.IsInfinity(heat) && heat >= HotspotHeatThreshold;

        public static bool CanSpawn(Point3D? hotspot, int activeHowlers, float cooldownRemaining) =>
            hotspot.HasValue && activeHowlers == 0 && cooldownRemaining <= 0.0f;
    }
}
