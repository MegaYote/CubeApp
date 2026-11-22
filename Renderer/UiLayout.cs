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
        public const float InventoryStartX = 5f;
        public const float InventoryStartY = 6f;
        public const float InventoryHotbarY = 88f;

        public static float Snap(float value) => MathF.Round(value);

        public static Vector2 Snap(Vector2 v) => new(MathF.Round(v.X), MathF.Round(v.Y));

        public static Vector2 Center(Vector2 display, Vector2 sizePixels)
            => Snap((display - sizePixels) * 0.5f);

        public static Vector2 Center(Vector2 display, Vector2 sizePixels, float topInset)
        {
            float maxX = Math.Max(0f, display.X - sizePixels.X);
            float maxY = Math.Max(topInset, display.Y - sizePixels.Y);
            return Snap(new Vector2(
                Math.Clamp((display.X - sizePixels.X) * 0.5f, 0f, maxX),
                Math.Clamp((display.Y - sizePixels.Y) * 0.5f, topInset, maxY)));
        }

        /// <summary>Chooses the largest whole-number pixel-art scale that fits a design surface.</summary>
        public static float FitScale(Vector2 display, Vector2 designSize, float margin = 24f,
            Vector2 fixedOverhead = default)
        {
            float availableX = Math.Max(1f, display.X - margin - fixedOverhead.X);
            float availableY = Math.Max(1f, display.Y - margin - fixedOverhead.Y);
            float fit = MathF.Floor(Math.Min(availableX / Math.Max(1f, designSize.X),
                availableY / Math.Max(1f, designSize.Y)));
            return Math.Clamp(fit, 1f, Scale);
        }

        public static Vector2 Design(Vector2 design) => Design(design, Scale);

        public static Vector2 Design(Vector2 design, float scale)
            => Snap(design * scale);

        public static Vector2 ScreenPoint(Vector2 origin, Vector2 design, float scale)
            => Snap(origin + Design(design, scale));

        public static Vector2 SlotPoint(Vector2 origin, int column, int row, float scale)
            => ScreenPoint(origin, new Vector2(
                SlotBorder + column * SlotPitch,
                SlotBorder + row * SlotPitch), scale);

        public static Vector2 InventoryBagPoint(Vector2 origin, int column, int row, float scale)
            => ScreenPoint(origin, new Vector2(
                InventoryStartX + column * SlotPitch + SlotBorder,
                InventoryStartY + row * SlotPitch + SlotBorder), scale);

        public static Vector2 InventoryHotbarPoint(Vector2 origin, int column, float scale)
            => ScreenPoint(origin, new Vector2(
                InventoryStartX + column * SlotPitch + SlotBorder,
                InventoryHotbarY + SlotBorder), scale);

        public static void SetCursor(Vector2 screen) => ImGui.SetCursorScreenPos(Snap(screen));
    }
}
