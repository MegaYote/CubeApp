using System;
using System.Numerics;
using ImGuiNET;

namespace Cubuild.Renderer
{
    /// <summary>
    /// Single source of truth for menu/container geometry. All sizes are DESIGN pixels from
    /// the pixel-art panels (18px slot pitch, 16px slot interior, 1px border) multiplied by
    /// one integer scale. Every window should center and place itself through these helpers
    /// so hitboxes and drawn slots can never drift apart.
    /// </summary>
    internal static class UiLayout
    {
        public const float Scale = 3f;
        public const float SlotPitch = 18f;
        public const float SlotSize = 16f;
        public const float SlotBorder = 1f;
        public const float PanelGap = 24f;

        public static Vector2 Snap(Vector2 v) => new(MathF.Round(v.X), MathF.Round(v.Y));

        public static Vector2 Center(Vector2 display, Vector2 sizePixels)
            => Snap((display - sizePixels) * 0.5f);

        public static Vector2 Design(Vector2 design) => design * Scale;

        public static void SetCursor(Vector2 screen) => ImGui.SetCursorScreenPos(Snap(screen));
    }
}
