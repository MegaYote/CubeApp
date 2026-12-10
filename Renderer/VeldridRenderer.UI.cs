using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;
using Veldrid;
using Veldrid.SPIRV;

namespace Cubuild.Renderer
{
    public sealed partial class VeldridRenderer : IRenderer, IDisposable
    {
        // Creative palette grouping. blocks.json has no category field (only items.json does), so
        // these are derived from the id and block flags. Purely presentational - it only
        // decides draw order and where the header rows go, nothing else depends on it.
        private static readonly string[] PaletteCategoryOrder =
        {
            "Stone & Dirt", "Wood", "Bricks & Tiles", "Colours", "Glass",
            "Ores", "Slabs & Stairs", "Doors", "Decorations", "Torches", "Utility",
        };

        private static void PushUiTheme()
        {
            // A restrained slate/steel palette keeps ImGui controls in the same visual family as
            // the game's pixel-art panels without replacing those panels or adding gradients.
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.92f, 0.94f, 0.94f, 1f));
            ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.055f, 0.075f, 0.09f, 0.96f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.36f, 0.43f, 0.47f, 1f));
            ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.10f, 0.14f, 0.17f, 1f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.16f, 0.25f, 0.29f, 1f));
            ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new Vector4(0.20f, 0.33f, 0.38f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.14f, 0.21f, 0.25f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.22f, 0.34f, 0.39f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.11f, 0.28f, 0.34f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Header, new Vector4(0.14f, 0.24f, 0.29f, 1f));
            ImGui.PushStyleColor(ImGuiCol.HeaderHovered, new Vector4(0.22f, 0.36f, 0.42f, 1f));
            ImGui.PushStyleColor(ImGuiCol.HeaderActive, new Vector4(0.17f, 0.31f, 0.37f, 1f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 0f);
        }

        private static void PopUiTheme()
        {
            ImGui.PopStyleVar(5);
            ImGui.PopStyleColor(12);
        }

        private static int CategoryRank(string cat)
        {
            int i = Array.IndexOf(PaletteCategoryOrder, cat);
            return i < 0 ? PaletteCategoryOrder.Length : i;
        }

        private static string PaletteCategory(int id)
        {
            string n = BlockRegistry.GetById(id).Id;
            if (n.EndsWith("_slab") || n.EndsWith("_slab_top") || n.EndsWith("_stairs"))
                return "Slabs & Stairs";
            if (n.Contains("door")) return "Doors";
            if (n.Contains("torch")) return "Torches";
            // Utility: stations and gadgets rather than building material.
            if (n == "workbench" || n == "carpenters_workbench" || n == "masons_workbench"
                || n == "kiln" || n == "forge" || n == "bomb") return "Utility";
            // Full blocks of a mined metal read alongside the ores they come from.
            if (n == "copper" || n == "iron" || n == "gold" || n == "diamond") return "Ores";
            if (n.EndsWith("ore")) return "Ores";
            // Reflective mirror faces belong with the translucent/reflective glass family.
            if (n == "mirror" || n == "disco") return "Glass";
            if (BlockRegistry.IsGlass(id)) return "Glass";
            if (BlockRegistry.IsCross(id)) return "Decorations";
            // Wood covers plain logs, the treated plank variants, and every rottingwood stage.
            if (n == "log" || n == "planks" || n == "treated_planks" || n == "leaves"
                || n == "sapling" || n == "sap" || n == "bookshelf"
                || n == "rottingwood" || n.StartsWith("rottingwood_")) return "Wood";
            if (n.Contains("brick") || n == "bricks" || n == "tiledstone") return "Bricks & Tiles";
            if (n.Contains("cloth") || n.Contains("plastic") || n == "wool") return "Colours";
            return "Stone & Dirt";
        }

        // Hide a few entries from the creative palette only. The items/blocks still exist,
        // can load from saves, and remain usable by worlds that already contain them.
        private static bool IsCreativeHiddenBlock(int id)
            => string.Equals(BlockRegistry.GetById(id).Id, "ceramic", StringComparison.OrdinalIgnoreCase);

        private static bool IsCreativeHiddenItem(int id)
        {
            var item = ItemRegistry.Get(id);
            string itemId = item.Id ?? "";
            if (string.Equals(itemId, "boat", StringComparison.OrdinalIgnoreCase)) return true;
            if (itemId.Contains("spear", StringComparison.OrdinalIgnoreCase)) return true;
            string tool = (item.ToolType ?? "").Trim().ToLowerInvariant();
            return tool is "pickaxe" or "shovel" or "axe";
        }

        private void DrawInventoryWindow(Vector2 displaySize)
        {
            if (_iconImGuiId == IntPtr.Zero || _blockIconUv == null) return;
            _hoveredInventorySlot = -1;

            bool survival = _hud.Mode == GameMode.Survival;
            if (survival && _hud.BagSlots == null) return;

            bool textured = survival && _inventoryImGuiId != IntPtr.Zero;
            float uiScale = UiLayout.FitScale(displaySize, new Vector2(190f, 120f));

            // Saved grid geometry from the textured E-menu branch, used to snap the cursor-held
            // stack to the same pixel grid as the painted slots.
            float winW, winH;
            if (textured)
            {
                // The original C++ E-menu: 190x111 background + a small header strip. The window
                // itself is invisible (NoBackground) so only the panel texture shows, floating
                // over the paused world instead of a black ImGui box.
                var inventorySize = UiLayout.Design(new Vector2(190f, 111f), uiScale);
                winW = inventorySize.X;
                winH = inventorySize.Y + 27f;
            }
            else
            {
                winW = Math.Max(1f, Math.Min(680, displaySize.X - 32));
                winH = Math.Max(1f, Math.Min(520, displaySize.Y - 64));
            }
            var invWinPos = UiLayout.Center(displaySize, new Vector2(winW, winH), 12f);
            float winX = invWinPos.X;
            float winY = invWinPos.Y;

            // Full-screen semi-transparent gray overlay - dims the game world, hotbar, and
            // healthbar behind the inventory, exactly the way Minecraft does.
            //
            // This has to be TWO passes. ImGui paints Background < Window < Foreground, and the
            // HUD (hotbar/health) lives on Foreground. A single Foreground dim therefore also
            // covers the inventory window itself, greying out the very panel you're using - which
            // is what the untextured creative palette hit. So:
            //   1. Background pass  -> dims the world, sits under every window
            //   2. Foreground pass -> re-dims ONLY the region outside the window rect, putting
            //                           the HUD back in shade without touching the panel.
            uint dimCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.10f, 0.10f, 0.65f));
            ImGui.GetBackgroundDrawList().AddRectFilled(Vector2.Zero, displaySize, dimCol);

            var fgOverlay = ImGui.GetForegroundDrawList();
            fgOverlay.AddRectFilled(Vector2.Zero, new Vector2(displaySize.X, winY), dimCol);                        // above
            fgOverlay.AddRectFilled(new Vector2(0f, winY + winH), displaySize, dimCol);                              // below
            fgOverlay.AddRectFilled(new Vector2(0f, winY), new Vector2(winX, winY + winH), dimCol);                   // left
            fgOverlay.AddRectFilled(new Vector2(winX + winW, winY), displaySize, dimCol);                             // right

            ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2(winX, winY)), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar;
            // Creative lists every block (130 of them) and THEN every item, so the content
            // always overflows this fixed-size window. With NoScrollbar the items sat below the
            // fold with no visual cue that there was anything down there - which made the
            // boat and minecart look like they were missing entirely. Give creative a real
            // scrollbar; the survival inventory is exactly sized and keeps it off.
            if (!textured) flags &= ~ImGuiWindowFlags.NoScrollbar;
            if (textured)
            {
                flags |= ImGuiWindowFlags.NoBackground;
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            }
            ImGui.Begin("##inventory", flags);
            if (survival)
                ImGui.Text("Left: pick/place   Right: half/drop 1   Shift: move   Outside: throw");
            else
                ImGui.TextColored(new Vector4(0f, 0f, 0f, 0f), "Creative - click a block to hold it, then click a hotbar slot");

            if (textured)
            {
                // Draw the original E-menu background and overlay the slots at the exact texture
                // coordinates from the C++ Inventory.h (SLOT_START_X/Y, SLOT_SIZE, HOTBAR_GAP).
                // Everything visual goes on the Foreground draw list so it sits on top of the
                // screen-wide dim overlay; the window layer only carries InvisibleButtons for clicks.
                float topY = ImGui.GetCursorPosY();
                var contentScreen = ImGui.GetCursorScreenPos();
                var fg = ImGui.GetForegroundDrawList();
                var inventorySize = UiLayout.Design(new Vector2(190f, 111f), uiScale);
                float bgW = inventorySize.X, bgH = inventorySize.Y;
                // contentScreen is the cursor AFTER the header text, so its Y already includes
                // topY - only the 4px gap is left to add.
                float imgTop = contentScreen.Y + 4f;
                uint fgTextCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
                fg.AddImage(_inventoryImGuiId, new Vector2(contentScreen.X, imgTop), new Vector2(contentScreen.X + bgW, imgTop + bgH), Vector2.Zero, Vector2.One);

                float slotPx = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale).X;
                float stepX = UiLayout.Design(new Vector2(UiLayout.SlotPitch), uiScale).X;
                float stepY = stepX;
                float startX = UiLayout.Design(new Vector2(UiLayout.InventoryStartX, 0f), uiScale).X;
                float startY = UiLayout.Design(new Vector2(0f, UiLayout.InventoryStartY), uiScale).Y;
                float hotbarY = UiLayout.Design(new Vector2(0f, UiLayout.InventoryHotbarY), uiScale).Y;
                float yBase = topY + 4f;
                // The painted slot cells have a 1px dark border on every side â€” inset the icon
                // by that border so the block art sits perfectly centered inside the cell opening.
                float borderPx = UiLayout.Design(new Vector2(UiLayout.SlotBorder), uiScale).X;

                for (int row = 0; row < 4; row++)
                {
                    for (int col = 0; col < 10; col++)
                    {
                        int slot = row * 10 + col;
                        var contents = (_hud.BagSlots != null && slot < _hud.BagSlots.Count)
                            ? _hud.BagSlots[slot] : default;
                        ImGui.SetCursorPos(UiLayout.Snap(new Vector2(startX + col * stepX + borderPx,
                            yBase + startY + row * stepY + borderPx)));
                        DrawInventorySlotCellAt($"bg{slot}", contents.ItemId, contents.Count, 0, slot, slotPx, fg, fgTextCol);
                    }
                }
                for (int i = 0; i < 10; i++)
                {
                    int bid = (_hud.Hotbar != null && i < _hud.Hotbar.Count) ? _hud.Hotbar[i] : 0;
                    int count = (_hud.HotbarCounts != null && i < _hud.HotbarCounts.Count) ? _hud.HotbarCounts[i] : 0;
                    ImGui.SetCursorPos(UiLayout.Snap(new Vector2(startX + i * stepX + borderPx,
                        yBase + hotbarY + borderPx)));
                    DrawInventorySlotCellAt($"hb{i}", bid, count, 1, i, slotPx, fg, fgTextCol);
                }
            }
            else if (survival)
            {
                // Fallback grid (no texture): 4 rows x 10 slots.
                for (int row = 0; row < 4; row++)
                {
                    for (int col = 0; col < 10; col++)
                    {
                        int slot = row * 10 + col;
                        var contents = (_hud.BagSlots != null && slot < _hud.BagSlots.Count)
                            ? _hud.BagSlots[slot] : default;
                        DrawInventorySlotCell($"bg{slot}", contents.ItemId, contents.Count, 0, slot, uiScale);
                        if (col != 9) ImGui.SameLine(0, UiLayout.Design(new Vector2(UiLayout.SlotPitch - UiLayout.SlotSize), uiScale).X);
                    }
                    if (row != 3) ImGui.Dummy(new Vector2(0, UiLayout.Design(new Vector2(UiLayout.SlotPitch - UiLayout.SlotSize), uiScale).Y));
                }
                ImGui.Dummy(new Vector2(0, 8));
                ImGui.Separator();
                ImGui.Text("Hotbar");
                for (int i = 0; i < 10; i++)
                {
                    int bid = (_hud.Hotbar != null && i < _hud.Hotbar.Count) ? _hud.Hotbar[i] : 0;
                    int count = (_hud.HotbarCounts != null && i < _hud.HotbarCounts.Count) ? _hud.HotbarCounts[i] : 0;
                    DrawInventorySlotCell($"hb{i}", bid, count, 1, i, uiScale);
                    if (i != 9) ImGui.SameLine(0, UiLayout.Design(new Vector2(UiLayout.SlotPitch - UiLayout.SlotSize), uiScale).X);
                }
            }
            else
            {
                int perRow = Math.Max(1, (int)(winW / 64f));
                // Creative palette. Clicking an entry does NOT shove it into the selected hotbar
                // slot - it goes on the CURSOR (like Minecraft's creative screen), and you then
                // click whichever bag or hotbar cell you want it in. That needs real slots on
                // screen, so the player's hotbar is drawn underneath the palette. Only the 10
                // hotbar slots: creative has infinite everything, so a 4-row bag is pure clutter.
                float cell = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale).X;
                float cellStep = UiLayout.Design(new Vector2(UiLayout.SlotPitch), uiScale).X;
                float slotsH = cellStep + 26f;
                float paletteH = Math.Max(60f, winH - 48f - slotsH - 8f);
                ImGui.BeginChild("##palette", new Vector2(0f, paletteH));
                int drawn = 0;
                // Blocks (isometric cube icons), grouped by category so related blocks sit
                // together instead of being scattered through declaration order.
                var blockIds = new List<int>();
                for (int id = 1; id < BlockRegistry.Count; id++)
                    if (BlockRegistry.IsInInventory(id) && !IsCreativeHiddenBlock(id)) blockIds.Add(id);
                blockIds.Sort((a, b) =>
                {
                    int ra = CategoryRank(PaletteCategory(a)), rb = CategoryRank(PaletteCategory(b));
                    if (ra != rb) return ra.CompareTo(rb);
                    return string.CompareOrdinal(
                        BlockRegistry.GetById(a).DisplayName, BlockRegistry.GetById(b).DisplayName);
                });

                string lastCategory = "";
                foreach (int id in blockIds)
                {
                    string cat = PaletteCategory(id);
                    if (cat != lastCategory)
                    {
                        if (drawn > 0) ImGui.NewLine();
                        lastCategory = cat;
                        // Keep the category row's exact height so the items stay in place, but
                        // don't draw the category name.
                        ImGui.TextColored(new Vector4(0f, 0f, 0f, 0f), cat);
                        ImGui.NewLine();
                    }
                    // Wrap on the REAL remaining width instead of a precomputed column count. The
                    // rendered cell pitch does not match the cellStep constant (ImGui scales
                    // the spacing), so perRow over-counted the columns and the surplus cells
                    // were laid out past the child window's clip rect, where ImGui silently
                    // drops them. That is what made anything landing in the last column -
                    // the minecart - invisible.
                    if (drawn > 0 && ImGui.GetContentRegionAvail().X < cellStep) ImGui.NewLine();
                    var uv = _blockIconUv[id];
                    string name = BlockRegistry.GetById(id).DisplayName;
                    ImGui.PushID(id);
                    if (DrawPaletteIconButton("##icon", _iconImGuiId, uv, new Vector2(cell), name))
                    {
                        _inventorySelections.Enqueue(id);
                    }
                    ImGui.PopID();
                    drawn++;
                    // Spacing must match cellStep EXACTLY (not the default SameLine gap), so
                    // the pitch stays uniform and the wrap test above stays accurate.
                    ImGui.SameLine(0, cellStep - cell);
                }
                // ...then genuine items (flat sprites from the items atlas).
                for (int id = ItemRegistry.ItemIdBase; id < ItemRegistry.Count; id++)
                {
                    if (!ItemRegistry.IsInInventory(id)) continue;
                    if (IsCreativeHiddenItem(id)) continue;
                    var uv = IconUv(id, out IntPtr iconTex);
                    if (iconTex == IntPtr.Zero) continue;
                    // Same real-width wrap as the block loop above.
                    if (drawn > 0 && ImGui.GetContentRegionAvail().X < cellStep) ImGui.NewLine();
                    string name = ItemRegistry.Get(id).DisplayName;
                    ImGui.PushID(id);
                    if (DrawPaletteIconButton("##itemicon", iconTex, uv, new Vector2(cell), name))
                    {
                        _inventorySelections.Enqueue(id);
                    }
                    ImGui.PopID();
                    drawn++;
                    ImGui.SameLine(0, cellStep - cell);
                }
                ImGui.EndChild();

                ImGui.TextColored(new Vector4(0f, 0f, 0f, 0f), "Hotbar - click a slot to place the held stack");
                // Just the 10 hotbar slots, so a cursor-held stack has somewhere to land.
                for (int i = 0; i < 10; i++)
                {
                    int bid = (_hud.Hotbar != null && i < _hud.Hotbar.Count) ? _hud.Hotbar[i] : 0;
                    int count = (_hud.HotbarCounts != null && i < _hud.HotbarCounts.Count) ? _hud.HotbarCounts[i] : 0;
                    DrawInventorySlotCell($"chb{i}", bid, count, 1, i, uiScale);
                    if (i != 9) ImGui.SameLine(0, cellStep - cell);
                }
            }

            ImGui.End();

            if (textured)
            {
                ImGui.PopStyleVar(); // WindowPadding
            }

            // Applies to creative too: the cursor stack and click-to-throw both matter once the
            // creative palette can hand you a stack to drag around.
            {
                QueueOutsideInventoryClick(new Vector2(winX, winY), new Vector2(winW, winH));

                // Draw the cursor-held stack floating at the mouse.
                if (_hud.HeldStack.HasValue)
                {
                    int bid = _hud.HeldStack.Value.ItemId;
                    var heldUv = IconUv(bid, out IntPtr heldTex);
                    if (heldTex != IntPtr.Zero)
                    {
                        var mp = ImGui.GetMousePos();
                        var drawList = ImGui.GetForegroundDrawList();

                        // Follow the cursor freely, same pixel-size as the slot cells (48px),
                        // so the stack looks like it belongs to the UI even when dragged between slots.
                        mp = UiLayout.Snap(mp);
                        float half = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale).X * 0.5f;
                        drawList.AddImage(heldTex, UiLayout.Snap(mp + new Vector2(-half, -half)), UiLayout.Snap(mp + new Vector2(half, half)),
                            new Vector2(heldUv.X, heldUv.Y), new Vector2(heldUv.X + heldUv.Z, heldUv.Y + heldUv.W));
                        DrawSlotDurabilityOverlay(drawList, mp - new Vector2(half), mp + new Vector2(half),
                            bid, _hud.HeldDurability);
                        int heldCount = _hud.HeldStack.Value.Count;
                        if (heldCount > 1)
                            drawList.AddText(mp + new Vector2(half - 16f, half - 17f), ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, 1)),
                                heldCount.ToString());
                    }
                }
            }
        }

        private void QueueOutsideInventoryClick(Vector2 windowMin, Vector2 windowSize)
        {
            var mouse = ImGui.GetMousePos();
            bool inside = mouse.X >= windowMin.X && mouse.X < windowMin.X + windowSize.X
                && mouse.Y >= windowMin.Y && mouse.Y < windowMin.Y + windowSize.Y;
            if (inside) return;
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) _inventoryClicks.Enqueue((2, 0, 0));
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right)) _inventoryClicks.Enqueue((2, 0, 1));
        }

        // One inventory slot cell: a 48px item icon (or a blank cell) with its count, wired to
        // the drag-click queue. kind: 0=bag, 1=hotbar, 3=quick-move. target: unified slot index
        // for clicks (bag 0..39, hotbar 40..49).
        private void DrawInventorySlotCell(string id, int itemId, int count, int kind, int target, float uiScale)
        {
            var min = UiLayout.Snap(ImGui.GetCursorScreenPos());
            var size = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale);
            var max = min + size;
            var fg = ImGui.GetForegroundDrawList();
            uint fill = ImGui.ColorConvertFloat4ToU32(new Vector4(0.12f, 0.15f, 0.18f, 1f));
            uint edge = ImGui.ColorConvertFloat4ToU32(new Vector4(0.55f, 0.60f, 0.64f, 1f));
            fg.AddRectFilled(min, max, fill);
            UiLayout.SetCursor(min);
            DrawInventorySlotCellAt(id, itemId, count, kind, target, size.X, fg,
                ImGui.ColorConvertFloat4ToU32(Vector4.One));
            // Draw the border last so even a full-size pixel icon cannot cover it.
            fg.AddRect(min, max, edge, 0f, 0, UiLayout.Design(new Vector2(UiLayout.SlotBorder), uiScale).X);
        }

        private bool DrawPaletteIconButton(string id, IntPtr texture, Vector4 uv, Vector2 size, string tooltip)
        {
            var min = UiLayout.Snap(ImGui.GetCursorScreenPos());
            UiLayout.SetCursor(min);
            ImGui.InvisibleButton(id, size);
            bool hovered = ImGui.IsItemHovered();
            bool clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
            var max = min + UiLayout.Snap(size);
            var draw = ImGui.GetWindowDrawList();
            uint fill = ImGui.ColorConvertFloat4ToU32(hovered
                ? new Vector4(0.33f, 0.43f, 0.47f, 1f)
                : new Vector4(0.12f, 0.15f, 0.18f, 1f));
            uint edge = ImGui.ColorConvertFloat4ToU32(new Vector4(0.48f, 0.54f, 0.58f, 1f));
            draw.AddRectFilled(min, max, fill);
            if (texture != IntPtr.Zero)
                draw.AddImage(texture, min, max, new Vector2(uv.X, uv.Y), new Vector2(uv.X + uv.Z, uv.Y + uv.W));
            draw.AddRect(min, max, edge);
            if (hovered) ImGui.SetTooltip(tooltip);
            return clicked;
        }

        /// <summary>
        /// Draws a stack count in the bottom-right corner INSIDE the slot the previous widget
        /// occupied. It must be a draw-list overlay rather than a SameLine + Text sibling: a
        /// sibling becomes part of the layout, widens the row, and pushes the neighbouring
        /// slots apart instead of staying contained in the cell.
        ///
        /// Also the single place the "show a count?" rule lives for the untextured menus, which
        /// is what the textured E-menu already does (and fixes audit bug #12, where the
        /// fallback grid showed counts at &gt;0 while the textured one hid them at 1).
        /// </summary>
        private static void DrawSlotCountOverlay(int itemId, int count)
        {
            if (count <= 1 || ItemRegistry.StackSizeOf(itemId) <= 1) return;

            var fg = ImGui.GetForegroundDrawList();
            var pos = ImGui.GetItemRectMax() - new Vector2(18f, 17f);
            uint ink = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
            uint shadow = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.85f));
            string text = count.ToString();
            fg.AddText(pos + new Vector2(1f, 1f), shadow, text); // drop shadow, for bright icons
            fg.AddText(pos, ink, text);
        }
        // whose item icon + count are drawn on the Foreground draw list so they sit on top of
        // the screen-wide dim overlay.
        private void DrawInventorySlotCellAt(string id, int itemId, int count, int kind, int target, float slotPx, ImDrawListPtr fg, uint fgTextCol)
        {
            int unified = kind == 1 ? 40 + target : target;
            bool shift = ImGui.IsKeyDown(ImGuiKey.LeftShift) || ImGui.IsKeyDown(ImGuiKey.RightShift);
            ImGui.PushID(id);

            // Always an invisible button â€” clicks are handled here, visuals are on the
            // foreground list so they paint over the dim overlay (and the hotbar/health).
            ImGui.InvisibleButton($"##{id}", new Vector2(slotPx, slotPx));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && shift) _inventoryClicks.Enqueue((3, unified, 0));
            else if (ImGui.IsItemClicked(ImGuiMouseButton.Left)) _inventoryClicks.Enqueue((kind, unified, 0));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) _inventoryClicks.Enqueue((kind, unified, 1));
            bool hovered = false;
            if (ImGui.IsItemHovered())
            {
                _hoveredInventorySlot = unified;
                hovered = true;
                if (itemId > 0)
                    ImGui.SetTooltip(ItemTooltip(itemId, kind, target));
            }

            // Foreground visuals: a subtle white highlight on hover, then the item icon + count.
            if (hovered)
            {
                uint hoverCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.22f));
                fg.AddRectFilled(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), hoverCol);
            }
            // Check for flat sprite (items.png tile) first - e.g., sap, flint, etc.
                bool hasFlatSprite = TryGetFlatSpriteUv(itemId, out var cellUv, out IntPtr cellTex);
                if (!hasFlatSprite && itemId < BlockRegistry.Count)
                {
                    hasFlatSprite = TryGetBlockFlatSpriteUv(itemId, out cellUv, out cellTex);
                }
                if (!hasFlatSprite)
                {
                    cellUv = IconUv(itemId, out cellTex);
                }
                if (cellTex != IntPtr.Zero)
                {
                    var rmin = ImGui.GetItemRectMin();
                    var rmax = ImGui.GetItemRectMax();
                    fg.AddImage(cellTex, rmin, rmax,
                        new Vector2(cellUv.X, cellUv.Y), new Vector2(cellUv.X + cellUv.Z, cellUv.Y + cellUv.W));
                    // Tools (stack size 1) don't show a count, like Minecraft.
                    if (count > 1 && ItemRegistry.StackSizeOf(itemId) > 1)
                        fg.AddText(rmax - new Vector2(16, 17), fgTextCol, count.ToString());
                }
            DrawSlotDurabilityOverlay(fg, ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
                itemId, SlotDamage(itemId, kind, target));

            ImGui.PopID();
        }

        /// <summary>
        /// Draws the player bag + hotbar strip beneath a container panel, reusing the E-menu's
        /// inventory.png and its exact slot geometry (design px: bag (5+18c, 6+18r), hotbar
        /// (5+18i, 88), cell 16x16 with a 1px border inset) and click kinds 0 = bag,
        /// 1 = hotbar - so the cursor stack drags freely between the panel and the bag.
        /// </summary>
        private void DrawInventoryStripBelow(Vector2 origin, float uiScale, Vector2 contentScreen,
            ImDrawListPtr fg, uint fgTextCol)
        {
            float slotPx = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale).X;
            float invTop = origin.Y;
            if (_inventoryImGuiId != IntPtr.Zero)
            {
                var invTopLeft = UiLayout.Snap(contentScreen + new Vector2(origin.X, invTop));
                fg.AddImage(_inventoryImGuiId, invTopLeft,
                    invTopLeft + UiLayout.Design(new Vector2(190f, 111f), uiScale), Vector2.Zero, Vector2.One);
                for (int row = 0; row < 4; row++)
                {
                    for (int col = 0; col < 10; col++)
                    {
                        int slot = row * 10 + col;
                        var contents = _hud.BagSlots != null && slot < _hud.BagSlots.Count
                            ? _hud.BagSlots[slot] : default;
                        var pos = UiLayout.InventoryBagPoint(invTopLeft, col, row, uiScale);
                        UiLayout.SetCursor(pos);
                        DrawInventorySlotCellAt($"cbg{slot}", contents.ItemId, contents.Count, 0, slot,
                            slotPx, fg, fgTextCol);
                    }
                }
                for (int i = 0; i < 10; i++)
                {
                    int bid = _hud.Hotbar != null && i < _hud.Hotbar.Count ? _hud.Hotbar[i] : 0;
                    int count = _hud.HotbarCounts != null && i < _hud.HotbarCounts.Count ? _hud.HotbarCounts[i] : 0;
                    var pos = UiLayout.InventoryHotbarPoint(invTopLeft, i, uiScale);
                    UiLayout.SetCursor(pos);
                    DrawInventorySlotCellAt($"chb{i}", bid, count, 1, i, slotPx, fg, fgTextCol);
                }
            }
            else
            {
                // No texture: plain grey cells so the menu is still usable.
                float stepX = UiLayout.Design(new Vector2(UiLayout.SlotPitch), uiScale).X;
                float stepY = stepX;
                float slotBorderPx = UiLayout.Design(new Vector2(UiLayout.SlotBorder), uiScale).X;
                uint slotBorder = ImGui.ColorConvertFloat4ToU32(new Vector4(0.55f, 0.58f, 0.62f, 0.9f));
                uint slotFill = ImGui.ColorConvertFloat4ToU32(new Vector4(0.13f, 0.16f, 0.19f, 1f));
                for (int row = 0; row < 4; row++)
                {
                    for (int col = 0; col < 10; col++)
                    {
                        int slot = row * 10 + col;
                        var contents = _hud.BagSlots != null && slot < _hud.BagSlots.Count
                            ? _hud.BagSlots[slot] : default;
                        var pos = new Vector2(origin.X + col * stepX, invTop + row * stepY);
                        DrawCraftingInvCell($"cbg{slot}", contents.ItemId, contents.Count, pos, 0, slot,
                            slotPx, slotBorderPx, slotFill, slotBorder, contentScreen, fg, fgTextCol);
                    }
                }
                for (int i = 0; i < 10; i++)
                {
                    int bid = _hud.Hotbar != null && i < _hud.Hotbar.Count ? _hud.Hotbar[i] : 0;
                    int count = _hud.HotbarCounts != null && i < _hud.HotbarCounts.Count ? _hud.HotbarCounts[i] : 0;
                    var pos = new Vector2(origin.X + i * stepX, invTop + 4f * stepY + UiLayout.Design(new Vector2(4f), uiScale).Y);
                    DrawCraftingInvCell($"chb{i}", bid, count, pos, 1, i,
                        slotPx, slotBorderPx, slotFill, slotBorder, contentScreen, fg, fgTextCol);
                }
            }
        }

        // Kiln / furnace screen. There is no kiln GUI art in the assets yet, so this is a plain
        // mockup drawn with rectangles and the standard slot cell: input and fuel on the left,
        // a flame gauge between them, the smelt progress arrow, and the output on the right.
        // Layout is in design pixels at the same 3x scale as the other panels.
        private void DrawSmeltWindow(Vector2 displaySize)
        {
            float uiScale = UiLayout.FitScale(displaySize, new Vector2(190f, 112f + 111f),
                fixedOverhead: new Vector2(0f, UiLayout.PanelGap * 2f));
            const float panelW = 176f, panelH = 112f;

            // The inventory strip below the panel, same as the crafting window.
            float invW = UiLayout.Design(new Vector2(190f, 0f), uiScale).X;
            float winW = Math.Max(invW, panelW * uiScale);
            float inventoryHeight = UiLayout.Design(new Vector2(0f, 111f), uiScale).Y;
            float panelHeight = UiLayout.Design(new Vector2(0f, panelH), uiScale).Y;
            float winH = panelHeight + UiLayout.PanelGap + inventoryHeight + UiLayout.PanelGap;
            var smeltWinPos = UiLayout.Center(displaySize, new Vector2(winW, winH), 12f);
            float winX = smeltWinPos.X;
            float winY = smeltWinPos.Y;
            Vector2 panelOffset = new((winW - panelW * uiScale) * 0.5f, 0f);

            var fgOverlay = ImGui.GetForegroundDrawList();
            uint dimCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.10f, 0.10f, 0.65f));
            fgOverlay.AddRectFilled(Vector2.Zero, displaySize, dimCol);

            ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2(winX, winY)), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoBackground;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.Begin("##smelt", flags);
            var contentScreen = ImGui.GetCursorScreenPos();
            var fg = ImGui.GetForegroundDrawList();
            uint fgTextCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));

            var panelTopLeft = UiLayout.Snap(contentScreen + panelOffset);
            uint panelCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.33f, 0.34f, 0.34f, 1f));
            uint cellCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.20f, 0.21f, 0.21f, 1f));
            fg.AddRect(panelTopLeft, panelTopLeft + new Vector2(panelW, panelH) * uiScale, panelCol, 4f * uiScale);

            // Cell design coords: input top-left, fuel below it, output to the right.
            var inputCell = new Vector2(8, 8);
            var fuelCell = new Vector2(8, 44);
            var outCell = new Vector2(140, 26);
            var cellSize = new Vector2(18, 18);
            foreach (var c in new[] { inputCell, fuelCell, outCell })
            {
                fg.AddRectFilled(panelTopLeft + c * uiScale, panelTopLeft + (c + cellSize) * uiScale, cellCol);
            }

            // Flame gauge: burns down as the fuel unit is consumed.
            float burn = Math.Clamp(_hud.SmeltBurnProgress, 0f, 1f);
            if (burn > 0f)
            {
                var flameBase = UiLayout.ScreenPoint(panelTopLeft, new Vector2(62, 44), uiScale);
                var flameSize = UiLayout.Design(new Vector2(14, 18), uiScale);
                uint flameCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.62f, 0.13f, 1f));
                fg.AddRectFilled(flameBase + new Vector2(0, flameSize.Y * (1f - burn)), flameBase + flameSize, flameCol);
            }
            fg.AddRect(panelTopLeft + new Vector2(62, 44) * uiScale, panelTopLeft + new Vector2(76, 62) * uiScale,
                ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.10f, 0.10f, 1f)), 2f * uiScale);

            // Smelt progress arrow pointing at the output.
            float prog = Math.Clamp(_hud.SmeltProgress, 0f, 1f);
            if (prog > 0f)
            {
                var barA = UiLayout.ScreenPoint(panelTopLeft, new Vector2(86, 32), uiScale);
                var barB = UiLayout.ScreenPoint(panelTopLeft, new Vector2(130, 38), uiScale);
                uint fillCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.85f, 0.85f, 0.85f, 1f));
                var filled = barA + (barB - barA) * prog;
                fg.AddRectFilled(barA, filled, fillCol);
            }

            // "Flame" / arrow labels so the mockup reads clearly.
            fg.AddText(UiLayout.ScreenPoint(panelTopLeft, new Vector2(8, 30), uiScale), ImGui.ColorConvertFloat4ToU32(new Vector4(0.9f, 0.9f, 0.9f, 1f)), "INPUT");
            fg.AddText(UiLayout.ScreenPoint(panelTopLeft, new Vector2(8, 66), uiScale), ImGui.ColorConvertFloat4ToU32(new Vector4(0.9f, 0.9f, 0.9f, 1f)), "FUEL");
            fg.AddText(UiLayout.ScreenPoint(panelTopLeft, new Vector2(138, 48), uiScale), ImGui.ColorConvertFloat4ToU32(new Vector4(0.9f, 0.9f, 0.9f, 1f)), "OUT");
            fg.AddText(UiLayout.ScreenPoint(panelTopLeft, new Vector2(86, 22), uiScale), ImGui.ColorConvertFloat4ToU32(new Vector4(0.75f, 0.75f, 0.75f, 1f)), "S M E L T");

            // The three cells. Click kinds: 6 = kiln slot (0 input, 1 fuel, 2 output).
            var inStack = _hud.SmeltInput ?? (0, 0);
            var fuelStack = _hud.SmeltFuel ?? (0, 0);
            var outStack = _hud.SmeltOutput ?? (0, 0);
            DrawSmeltCellAt("sin", inStack.ItemId, inStack.Count, inputCell, cellSize, 0, uiScale, panelOffset, contentScreen, fg, fgTextCol);
            DrawSmeltCellAt("sfue", fuelStack.ItemId, fuelStack.Count, fuelCell, cellSize, 1, uiScale, panelOffset, contentScreen, fg, fgTextCol);
            DrawSmeltCellAt("sout", outStack.ItemId, outStack.Count, outCell, cellSize, 2, uiScale, panelOffset, contentScreen, fg, fgTextCol);

            // Freight actions occupy their own aligned row below the slots. Their hit targets
            // use the same screen-space origin as the visible buttons.
            DrawSmeltActionButton("smeltload", "LOAD CART", 8,
                UiLayout.ScreenPoint(panelTopLeft, new Vector2(6, 84), uiScale),
                UiLayout.Design(new Vector2(80, 18), uiScale), fg, fgTextCol);
            DrawSmeltActionButton("smeltstore", "STORE OUTPUT", 9,
                UiLayout.ScreenPoint(panelTopLeft, new Vector2(90, 84), uiScale),
                UiLayout.Design(new Vector2(80, 18), uiScale), fg, fgTextCol);

            // Ghost preview of what the input will become, drawn in the empty output well.
            if (outStack.ItemId == 0 && _hud.SmeltOutputPreview > 0)
            {
                int prev = _hud.SmeltOutputPreview;
                var rmin = UiLayout.ScreenPoint(panelTopLeft, outCell, uiScale);
                var rmax = rmin + UiLayout.Design(cellSize, uiScale);
                if (TryGetFlatSpriteUv(prev, out var puv, out IntPtr ptex) && ptex != IntPtr.Zero)
                {
                    fg.AddImage(ptex, UiLayout.ScreenPoint(rmin, new Vector2(2), uiScale), rmax - UiLayout.Design(new Vector2(2), uiScale),
                        new Vector2(puv.X, puv.Y), new Vector2(puv.X + puv.Z, puv.Y + puv.W));
                }
                else
                {
                    var uv = IconUv(prev, out IntPtr tex);
                    if (tex != IntPtr.Zero)
                        fg.AddImage(tex, UiLayout.ScreenPoint(rmin, new Vector2(2), uiScale), rmax - UiLayout.Design(new Vector2(2), uiScale),
                            new Vector2(uv.X, uv.Y), new Vector2(uv.X + uv.Z, uv.Y + uv.W));
                }
            }

            // Why the last click was refused (e.g. raw ore in a kiln needs a forge).
            if (!string.IsNullOrEmpty(_hud.SmeltStatus))
            {
                uint warnCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.72f, 0.30f, 1f));
                fg.AddText(UiLayout.ScreenPoint(panelTopLeft,
                    new Vector2(2f, panelH + 5f / uiScale), uiScale), warnCol, _hud.SmeltStatus);
            }

            DrawInventoryStripBelow(new Vector2(0f, panelHeight + UiLayout.PanelGap), uiScale, contentScreen, fg, fgTextCol);
            ImGui.End();
            ImGui.PopStyleVar();

            QueueOutsideInventoryClick(new Vector2(winX, winY), new Vector2(winW, winH));

            // The cursor-held stack floats at the mouse, same as the E-menu and crafting
            // screens. Without this, taking input/fuel out of the kiln made it vanish.
            if (_hud.HeldStack.HasValue)
            {
                int heldId = _hud.HeldStack.Value.ItemId;
                var uv = IconUv(heldId, out IntPtr heldTex);
                if (heldTex != IntPtr.Zero)
                {
                    var mp = UiLayout.Snap(ImGui.GetMousePos());
                    float half = 16f * uiScale * 0.5f;
                    var drawList = ImGui.GetForegroundDrawList();
                    drawList.AddImage(heldTex, UiLayout.Snap(mp + new Vector2(-half, -half)), UiLayout.Snap(mp + new Vector2(half, half)),
                        new Vector2(uv.X, uv.Y), new Vector2(uv.X + uv.Z, uv.Y + uv.W));
                    DrawSlotDurabilityOverlay(drawList, mp - new Vector2(half), mp + new Vector2(half),
                        heldId, _hud.HeldDurability);
                    int heldCount = _hud.HeldStack.Value.Count;
                    if (heldCount > 1)
                        drawList.AddText(mp + new Vector2(half - 16f, half - 17f), fgTextCol, heldCount.ToString());
                }
            }
        }

        /// <summary>Draws one kiln cell with its icon and click target.</summary>
        private void DrawSmeltCellAt(string id, int itemId, int count, Vector2 cell, Vector2 cellSize,
            int target, float uiScale, Vector2 panelOffset, Vector2 contentScreen,
            ImDrawListPtr fg, uint fgTextCol)
        {
            // Use the same screen-space origin as the panel rectangles. GetWindowPos() is the
            // outer window rect (it includes the border), so mixing it with content-relative
            // coordinates could shift the hitbox a pixel or two away from the drawn cell.
            var screenMin = UiLayout.ScreenPoint(contentScreen + panelOffset, cell, uiScale);
            var screenMax = screenMin + UiLayout.Design(cellSize, uiScale);
            UiLayout.SetCursor(screenMin);
            DrawCraftingCellAt(id, itemId, count, screenMin, screenMax, 6, target,
                UiLayout.Design(new Vector2(1f), uiScale).X,
                UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale).X, fg, fgTextCol);
        }

        private void DrawSmeltActionButton(string id, string label, int clickKind, Vector2 screenMin,
            Vector2 size, ImDrawListPtr fg, uint textCol)
        {
            screenMin = UiLayout.Snap(screenMin);
            size = UiLayout.Snap(size);
            UiLayout.SetCursor(screenMin);
            ImGui.InvisibleButton("##" + id, size);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left)) _inventoryClicks.Enqueue((clickKind, 0, 0));

            bool hovered = ImGui.IsItemHovered();
            uint fill = ImGui.ColorConvertFloat4ToU32(hovered
                ? new Vector4(0.38f, 0.48f, 0.52f, 1f)
                : new Vector4(0.27f, 0.34f, 0.37f, 1f));
            uint border = ImGui.ColorConvertFloat4ToU32(new Vector4(0.72f, 0.78f, 0.80f, 1f));
            fg.AddRectFilled(screenMin, screenMin + size, fill, 4f);
            fg.AddRect(screenMin, screenMin + size, border, 4f);
            var labelSize = ImGui.CalcTextSize(label);
            fg.AddText(screenMin + (size - labelSize) * 0.5f, textCol, label);
        }

        // Workbench crafting menu: the user's 111x49 design scaled 3x to match the
        // survival E-menu's uiScale (DrawInventoryWindow uses 3.0f). Layout (design px):
        //   2x2 grid cells at (7,7),(24,7),(7,25),(24,25), each 16x17
        //   result well (79,16) 11x17 — left click crafts the shown recipe
        //   cursor cell (91,16) 13x17 — shows the held stack (display only)
        // Below the panel: the player inventory, Minecraft-style — 4 rows x 10 bag slots
        // + a hotbar row (10-wide, so the window is wider than the panel art, which floats
        // centered above it). Bag/hotbar slots reuse E-menu click kinds 0/1 so the cursor
        // drags items straight from the inventory into the crafting grid.
        // Clicks ride the inventory click queue: kind 4 = grid slot (target 0..3),
        // kind 5 = result. Program maps them to GameWorld.CraftingClickSlot / TryCraft.
        private void DrawCraftingWindow(Vector2 displaySize)
        {
            // The mason's bench is the only station that gets the copper panel art.
            int _masonsWorkbenchId = BlockRegistry.GetId("masons_workbench");
            // A table shows the 3x3 panel (129x66), the pack shows the 2x2 one (111x49).
            bool big = _hud.CraftingGridSize >= 3;
            float imgW = big ? 129f : 111f;
            float imgH = big ? 66f : 49f;
            float uiScale = UiLayout.FitScale(displaySize, new Vector2(190f, imgH + 111f),
                fixedOverhead: new Vector2(0f, UiLayout.PanelGap * 2f));
            // The mason's bench gets the copper panel; every other table the stone one.
            IntPtr panelTex = !big ? _craftingImGuiId
                : (_hud.CraftingTableId == _masonsWorkbenchId ? _masonryCraftingImGuiId : _bigCraftingImGuiId);
            // Inventory section below the panel uses the E-menu texture (190x111 design),
            // which is wider than the crafting art; the art floats centered above it.
            float invW = UiLayout.Design(new Vector2(190f, 0f), uiScale).X;
            float winW = invW;
            float panelHeight = UiLayout.Design(new Vector2(0f, imgH), uiScale).Y;
            float inventoryHeight = UiLayout.Design(new Vector2(0f, 111f), uiScale).Y;
            float panelGap = UiLayout.PanelGap;
            float winH = panelHeight + panelGap + inventoryHeight + panelGap;
            var winPos = UiLayout.Center(displaySize, new Vector2(winW, winH), 12f);
            float winX = winPos.X;
            float winY = winPos.Y;
            // Panel art sits centered above the inventory section.
            Vector2 artOffset = UiLayout.Snap(new Vector2((winW - imgW * uiScale) * 0.5f, 0f));

            // Dim the world behind the panel, like the E-menu.
            var fgOverlay = ImGui.GetForegroundDrawList();
            uint dimCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.10f, 0.10f, 0.65f));
            fgOverlay.AddRectFilled(Vector2.Zero, displaySize, dimCol);

            ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2(winX, winY)), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoBackground;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.Begin("##crafting", flags);
            var contentScreen = ImGui.GetCursorScreenPos();
            var fg = ImGui.GetForegroundDrawList();
            uint fgTextCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));

            // The panel art (or a plain fallback if the texture is missing), centered
            // horizontally above the inventory section.
            var artTopLeft = UiLayout.Snap(contentScreen + artOffset);
            if (panelTex != IntPtr.Zero)
            {
                fg.AddImage(panelTex, artTopLeft, artTopLeft + UiLayout.Design(new Vector2(imgW, imgH), uiScale), Vector2.Zero, Vector2.One);
            }
            else
            {
                uint panelCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.33f, 0.34f, 0.34f, 1f));
                uint cellCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.20f, 0.21f, 0.21f, 1f));
                fg.AddRectFilled(artTopLeft, artTopLeft + UiLayout.Design(new Vector2(imgW, imgH), uiScale), panelCol);
                // The grid box, then the result well beside it.
                fg.AddRectFilled(UiLayout.ScreenPoint(artTopLeft, new Vector2(7f), uiScale),
                    UiLayout.ScreenPoint(artTopLeft, new Vector2(7f + (big ? 3 : 2) * 18f), uiScale), cellCol);
                var well = big ? new Vector2(105, 25) : new Vector2(87, 16);
                fg.AddRectFilled(UiLayout.ScreenPoint(artTopLeft, well, uiScale),
                    UiLayout.ScreenPoint(artTopLeft, well + new Vector2(16f, 16f), uiScale), cellCol);
            }

            // Grid cells. Both panels share the same 18px design pitch starting at (7,7):
            // the 2x2 art uses the first two columns/rows, the 3x3 adds a third.
            int cols = big ? 3 : 2;
            int gridSlots = cols * cols;
            var gridSize = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale);
            for (int i = 0; i < gridSlots; i++)
            {
                var cell = new Vector2(7 + (i % cols) * 18, 7 + (i / cols) * 18);
                var screenMin = UiLayout.ScreenPoint(artTopLeft, cell, uiScale);
                var screenMax = screenMin + gridSize;
                // Translate the visible cell into the 3-wide backing grid. On a 2x2 panel
                // this is not identity - without it the bottom-left cell would point at the
                // wrong slot (and land outside the box, refusing the click entirely).
                int gridIndex = GameWorld.DisplaySlotToGrid(i, cols);
                (int ItemId, int Count) contents = _hud.CraftingSlots != null && gridIndex >= 0
                    && gridIndex < _hud.CraftingSlots.Count
                    ? _hud.CraftingSlots[gridIndex] : (0, 0);
                UiLayout.SetCursor(screenMin);
                DrawCraftingCellAt($"cg{i}", contents.ItemId, contents.Count, screenMin, screenMax,
                    4, gridIndex, UiLayout.Design(new Vector2(1f), uiScale).X, gridSize.X, fg, fgTextCol);
            }

            // Result well: shows the crafted product; left click crafts.
            {
                var well = big ? new Vector2(105, 25) : new Vector2(87, 16);
                var wellSize = new Vector2(16, 16);
                var screenMin = UiLayout.ScreenPoint(artTopLeft, well, uiScale);
                var screenMax = screenMin + UiLayout.Design(wellSize, uiScale);
                UiLayout.SetCursor(screenMin);
                int resId = _hud.CraftingResult?.ItemId ?? 0;
                int resCount = _hud.CraftingResult?.Count ?? 0;
                DrawCraftingCellAt("cres", resId, resCount, screenMin, screenMax, 5, 0,
                    UiLayout.Design(new Vector2(4f), uiScale).X,
                    UiLayout.Design(new Vector2(15f), uiScale).X, fg, fgTextCol);
            }

            // Cursor cell: was a display-only copy of the held stack, but it made the picked
            // item appear in the design's output-area box until it was put back down. Removed;
            // the held stack already floats at the mouse cursor like the E-menu.

            // ---- player inventory below the panel ----
            if (!string.IsNullOrWhiteSpace(_hud.CraftingStatus))
            {
                uint feedback = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.72f, 0.30f, 1f));
                fg.AddText(UiLayout.Snap(contentScreen + new Vector2(4f, panelHeight + 4f)),
                    feedback, _hud.CraftingStatus);
            }
            DrawInventoryStripBelow(new Vector2(0f, panelHeight + panelGap), uiScale, contentScreen, fg, fgTextCol);

            ImGui.End();
            ImGui.PopStyleVar(); // WindowPadding

            // Clicks outside the window throw items, matching the E-menu.
            QueueOutsideInventoryClick(new Vector2(winX, winY), new Vector2(winW, winH));

            // The cursor-held stack floats at the mouse, like the E-menu.
            if (_hud.HeldStack.HasValue)
            {
                int bid = _hud.HeldStack.Value.ItemId;
                var heldUv2 = IconUv(bid, out IntPtr heldTex2);
                if (heldTex2 != IntPtr.Zero)
                {
                    var mp = UiLayout.Snap(ImGui.GetMousePos());
                    var drawList = ImGui.GetForegroundDrawList();
                    float half = UiLayout.Design(new Vector2(UiLayout.SlotSize), uiScale).X * 0.5f;
                    drawList.AddImage(heldTex2, UiLayout.Snap(mp + new Vector2(-half, -half)), UiLayout.Snap(mp + new Vector2(half, half)),
                        new Vector2(heldUv2.X, heldUv2.Y), new Vector2(heldUv2.X + heldUv2.Z, heldUv2.Y + heldUv2.W));
                    DrawSlotDurabilityOverlay(drawList, mp - new Vector2(half), mp + new Vector2(half),
                        bid, _hud.HeldDurability);
                    int heldCount = _hud.HeldStack.Value.Count;
                    if (heldCount > 1)
                        drawList.AddText(mp + new Vector2(half - 16f, half - 17f),
                            ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, 1)), heldCount.ToString());
                }
            }
        }

        // Compact ore-cart cargo panel above the standard player inventory. Cargo clicks use
        // kind 7 and share the normal cursor stack, matching the other container interactions.
        private void DrawOreCartWindow(Vector2 displaySize)
        {
            float uiScale = UiLayout.FitScale(displaySize, new Vector2(190f, 54f + 111f),
                fixedOverhead: new Vector2(0f, UiLayout.PanelGap * 2f));
            float invW = UiLayout.Design(new Vector2(190f, 0f), uiScale).X;
            float slotPx = UiLayout.Design(new Vector2(14f), uiScale).X;
            float pitch = UiLayout.Design(new Vector2(17f), uiScale).X;
            float slotsY = Math.Max(UiLayout.Design(new Vector2(0f, 23f), uiScale).Y, 66f);
            float cargoH = Math.Max(UiLayout.Design(new Vector2(0f, 54f), uiScale).Y,
                slotsY + pitch + slotPx);
            float winW = invW;
            float panelGap = UiLayout.PanelGap;
            float inventoryHeight = UiLayout.Design(new Vector2(0f, 111f), uiScale).Y;
            float winH = cargoH + panelGap + inventoryHeight + panelGap;
            var cartWinPos = UiLayout.Center(displaySize, new Vector2(winW, winH), 12f);
            float winX = cartWinPos.X;
            float winY = cartWinPos.Y;

            uint dimCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.10f, 0.10f, 0.68f));
            ImGui.GetForegroundDrawList().AddRectFilled(Vector2.Zero, displaySize, dimCol);
            ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2(winX, winY)), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoBackground;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.Begin("##orecartcargo", flags);
            var contentScreen = ImGui.GetCursorScreenPos();
            var fg = ImGui.GetForegroundDrawList();
            uint textCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
            uint mutedCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.83f, 0.86f, 0.88f, 1f));
            uint panelCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.16f, 0.18f, 0.20f, 0.98f));
            uint cellCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.08f, 0.09f, 0.10f, 1f));
            uint edgeCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.55f, 0.60f, 0.64f, 1f));

            var panelMin = contentScreen;
            var panelMax = panelMin + new Vector2(winW, cargoH);
            fg.AddRectFilled(panelMin, panelMax, panelCol, 5f);
            fg.AddText(UiLayout.Snap(panelMin + new Vector2(12f, 8f)), textCol, "Ore Cart Cargo · heavy only");
            fg.AddText(UiLayout.Snap(panelMin + new Vector2(12f, 30f)), mutedCol, "L: take / place");
            fg.AddText(UiLayout.Snap(panelMin + new Vector2(12f, 46f)), mutedCol, "R: half / 1 · E/Esc close");

            float slotsX = (winW - pitch * 4f) * 0.5f;
            for (int i = 0; i < OreCartEntity.CargoSlotCount; i++)
            {
                int row = i / 4, col = i % 4;
                var pos = new Vector2(slotsX + col * pitch, slotsY + row * pitch);
                var screenMin = UiLayout.Snap(contentScreen + pos);
                var screenMax = screenMin + new Vector2(slotPx, slotPx);
                fg.AddRectFilled(screenMin, screenMax, cellCol);
                fg.AddRect(screenMin, screenMax, edgeCol, 0f, 0, 2f);
                var contents = _hud.OreCartSlots != null && i < _hud.OreCartSlots.Count
                    ? _hud.OreCartSlots[i] : default;
                UiLayout.SetCursor(screenMin);
                DrawCraftingCellAt($"ocargo{i}", contents.ItemId, contents.Count, screenMin, screenMax,
                    7, i, UiLayout.Design(new Vector2(1f), uiScale).X,
                    UiLayout.Design(new Vector2(12f), uiScale).X, fg, textCol);
            }

            DrawInventoryStripBelow(new Vector2(0f, cargoH + panelGap), uiScale, contentScreen, fg, textCol);
            ImGui.End();
            ImGui.PopStyleVar();

            QueueOutsideInventoryClick(new Vector2(winX, winY), new Vector2(winW, winH));

            if (_hud.HeldStack.HasValue)
            {
                int itemId = _hud.HeldStack.Value.ItemId;
                var uv = IconUv(itemId, out IntPtr texture);
                if (texture != IntPtr.Zero)
                {
                    var mouse = UiLayout.Snap(ImGui.GetMousePos());
                    float half = UiLayout.Design(new Vector2(16f), uiScale).X * 0.5f;
                    var drawList = ImGui.GetForegroundDrawList();
                    drawList.AddImage(texture, UiLayout.Snap(mouse + new Vector2(-half, -half)), UiLayout.Snap(mouse + new Vector2(half, half)),
                        new Vector2(uv.X, uv.Y), new Vector2(uv.X + uv.Z, uv.Y + uv.W));
                    DrawSlotDurabilityOverlay(drawList, mouse - new Vector2(half), mouse + new Vector2(half),
                        itemId, _hud.HeldDurability);
                    int count = _hud.HeldStack.Value.Count;
                    if (count > 1)
                        drawList.AddText(mouse + new Vector2(half - 16f, half - 17f), textCol, count.ToString());
                }
            }
        }

        // One inventory slot in the crafting menu's lower section: a painted cell background
        // (dark fill + light border, like Minecraft) on the Foreground list, then the shared
        // E-menu cell logic on top for clicks/hover/icon/count (kind 0 = bag, 1 = hotbar).
        private void DrawCraftingInvCell(string id, int itemId, int count, Vector2 pos,
            int kind, int target, float slotPx, float borderPx, uint fillCol, uint borderCol,
            Vector2 contentScreen, ImDrawListPtr fg, uint fgTextCol)
        {
            var screenMin = UiLayout.Snap(contentScreen + pos);
            var screenMax = screenMin + UiLayout.Snap(new Vector2(slotPx, slotPx));
            fg.AddRectFilled(screenMin, screenMax, fillCol);
            UiLayout.SetCursor(screenMin);
            DrawInventorySlotCellAt(id, itemId, count, kind, target, slotPx, fg, fgTextCol);
            fg.AddRect(screenMin, screenMax, borderCol, 0f, 0, borderPx);
        }

        // One crafting cell: invisible click target (window layer) whose item icon + count are
        // drawn on the Foreground list so they sit on top of the dim overlay. kind 4 = grid slot
        // (target 0..3), kind 5 = result well. inset/size are in SCREEN pixels.
        private void DrawCraftingCellAt(string id, int itemId, int count, Vector2 screenMin, Vector2 screenMax,
            int kind, int target, float inset, float iconSize, ImDrawListPtr fg, uint fgTextCol)
        {
            screenMin = UiLayout.Snap(screenMin);
            screenMax = UiLayout.Snap(screenMax);
            inset = UiLayout.Snap(inset);
            iconSize = UiLayout.Snap(iconSize);
            ImGui.PushID(id);
            ImGui.InvisibleButton($"##{id}", screenMax - screenMin);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left)) _inventoryClicks.Enqueue((kind, target, 0));
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) _inventoryClicks.Enqueue((kind, target, 1));
            bool hovered = false;
            if (ImGui.IsItemHovered())
            {
                hovered = true;
                if (itemId > 0)
                {
                    string name = ItemTooltip(itemId, kind, target);
                    ImGui.SetTooltip(kind == 5 ? $"Craft {name}" : name);
                }
            }

            if (hovered)
            {
                uint hoverCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.22f));
                fg.AddRectFilled(screenMin, screenMax, hoverCol);
            }
            var cellUv = IconUv(itemId, out IntPtr cellTex);
            if (cellTex != IntPtr.Zero)
            {
                var iconMin = screenMin + new Vector2(inset, inset);
                fg.AddImage(cellTex, iconMin, iconMin + new Vector2(iconSize, iconSize),
                    new Vector2(cellUv.X, cellUv.Y), new Vector2(cellUv.X + cellUv.Z, cellUv.Y + cellUv.W));
                if (count > 1 && ItemRegistry.StackSizeOf(itemId) > 1)
                    fg.AddText(screenMax - new Vector2(16, 17), fgTextCol, count.ToString());
            }
            DrawSlotDurabilityOverlay(fg, screenMin, screenMax, itemId, SlotDamage(itemId, kind, target));
            ImGui.PopID();
        }

        private int SlotDamage(int itemId, int kind, int target)
        {
            if (itemId <= 0) return 0;
            if (kind == 0 && _hud.BagSlots != null && (uint)target < (uint)_hud.BagSlots.Count)
                return _hud.BagSlots[target].Damage;
            if (kind == 1 && _hud.HotbarDamage != null && (uint)target < (uint)_hud.HotbarDamage.Count)
                return _hud.HotbarDamage[target];
            if (kind == 7 && _hud.OreCartSlots != null && (uint)target < (uint)_hud.OreCartSlots.Count)
                return _hud.OreCartSlots[target].Damage;
            return 0;
        }

        private string ItemTooltip(int itemId, int kind, int target)
        {
            string name = ItemRegistry.Get(itemId).DisplayName;
            int maxDamage = ItemRegistry.DurabilityOf(itemId);
            if (maxDamage <= 0) return name;
            int damage = Math.Clamp(SlotDamage(itemId, kind, target), 0, maxDamage - 1);
            return $"{name}\nDurability: {maxDamage - damage} / {maxDamage}";
        }

        private static void DrawSlotDurabilityOverlay(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            int itemId, int damage)
        {
            int maximum = ItemRegistry.DurabilityOf(itemId);
            if (itemId <= 0 || maximum <= 0) return;
            float fraction = 1f - Math.Clamp(damage, 0, maximum) / (float)maximum;
            var barMin = new Vector2(min.X + 3f, max.Y - 5f);
            var barMax = new Vector2(max.X - 3f, max.Y - 2f);
            uint bg = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.88f));
            var color = fraction > 0.5f
                ? new Vector4(0.20f, 0.88f, 0.28f, 1f)
                : fraction > 0.2f ? new Vector4(0.98f, 0.74f, 0.12f, 1f)
                : new Vector4(0.95f, 0.20f, 0.16f, 1f);
            drawList.AddRectFilled(barMin, barMax, bg);
            if (fraction > 0f)
                drawList.AddRectFilled(barMin, new Vector2(barMin.X + (barMax.X - barMin.X) * fraction, barMax.Y),
                    ImGui.ColorConvertFloat4ToU32(color));
        }

        // Biome teleport menu (B key): lists every biome, clicking one queues a teleport request
        // that Program consumes to find and jump to the nearest location of that biome. The last
        // entry is special: the Great Pyramid has a fixed once-per-world location.
        private static readonly string[] BiomeMenuNames = { "Ocean", "Plains", "Hills", "Mountains", "Desert", "The Great Pyramid" };

        private void DrawBiomeMenu(Vector2 displaySize)
        {
            float winW = Math.Max(1f, Math.Min(280, displaySize.X - 24f));
            float winH = Math.Max(1f, Math.Min(360f, displaySize.Y - 24f));
            ImGui.SetNextWindowPos(UiLayout.Center(displaySize, new Vector2(winW, winH), 12f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGui.Begin("##biomemenu", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse);
            ImGui.Text("Teleport to nearest biome");
            ImGui.Separator();
            foreach (var name in BiomeMenuNames)
            {
                if (ImGui.Button(name, new Vector2(Math.Max(1f, ImGui.GetContentRegionAvail().X), 32)))
                {
                    _biomeSelections.Enqueue(name);
                }
                ImGui.Spacing();
            }
            ImGui.End();
        }

        // Tiles the dirt block texture across the screen - the classic menu background.
        // Uses the BACKGROUND draw list so the ImGui menu windows render on top of it.
        private void DrawDirtBackground(Vector2 screenSize, string blockName = "dirt")
        {
            if (_terrainImGuiId == IntPtr.Zero) return;
            var dirt = BlockRegistry.Get(blockName).AllTexture;
            if (!dirt.HasValue) return;
            var tr = dirt.Value;
            float u0 = tr.X / _atlasWidth;
            float v0 = tr.Y / _atlasHeight;
            float uw = tr.Width / _atlasWidth;
            float vh = tr.Height / _atlasHeight;
            var drawList = ImGui.GetBackgroundDrawList();
            const float tile = 48f;
            uint tint = ImGui.ColorConvertFloat4ToU32(new Vector4(0.72f, 0.72f, 0.72f, 1f));
            for (float y = 0; y < screenSize.Y; y += tile)
            {
                for (float x = 0; x < screenSize.X; x += tile)
                {
                    drawList.AddImage(_terrainImGuiId,
                        new Vector2(x, y),
                        new Vector2(Math.Min(x + tile, screenSize.X), Math.Min(y + tile, screenSize.Y)),
                        new Vector2(u0, v0), new Vector2(u0 + uw, v0 + vh), tint);
                }
            }
        }

        // The title / create-world / pause menus. Driven by MenuState (shared with Program).
        private void DrawMenu()
        {
            var m = _hud.Menu;
            if (m == null) return;
            var io = ImGui.GetIO();
            var size = io.DisplaySize;

            // The loading screen uses the same dirt background as the title, with a phase name +
            // progress bars on top.
            if (m.Screen == GameScreen.Loading)
            {
                DrawLoadingScreen(m, size);
                return;
            }

            // The title/create screens get the dirt background; the pause and death menus just dim
            // the frozen world behind them with a translucent wash (no tiled image).
            bool settingsOverPausedWorld = m.Screen == GameScreen.Settings
                && m.SettingsReturnTo == GameScreen.Paused;
            if (m.Screen == GameScreen.Paused || settingsOverPausedWorld)
            {
                uint tint = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.45f));
                ImGui.GetBackgroundDrawList().AddRectFilled(Vector2.Zero, size, tint);
            }
            else if (m.Screen == GameScreen.Dead)
            {
                // Death screen: a red gradient over the player's existing camera view. Built from
                // stacked translucent rects (more opaque toward the bottom) so the frozen world
                // shows through dimly rather than being hidden behind a tiled image.
                var bg = ImGui.GetBackgroundDrawList();
                int bands = 24;
                for (int i = 0; i < bands; i++)
                {
                    float t0 = (float)i / bands;
                    float t1 = (float)(i + 1) / bands;
                    float alpha = 0.15f + 0.45f * t0; // darker toward the bottom
                    uint c = ImGui.ColorConvertFloat4ToU32(new Vector4(0.35f, 0f, 0f, alpha));
                    bg.AddRectFilled(
                        new Vector2(0, size.Y * t0),
                        new Vector2(size.X, size.Y * t1),
                        c);
                }
            }
            else
            {
                DrawDirtBackground(size);
            }

            ImGuiWindowFlags windowFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoScrollWithMouse;

            if (m.Screen == GameScreen.Title)
            {
                // Logo sits at the top-center of the screen.
                float logoH = Math.Min(224f, Math.Max(48f, size.Y * 0.3f));
                float logoW = logoH;
                float logoY = 30f;
                if (_logoImGuiId != IntPtr.Zero)
                {
                    ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2((size.X - logoW) / 2f, logoY)), ImGuiCond.Always);
                    ImGui.SetNextWindowSize(new Vector2(logoW, logoH), ImGuiCond.Always);
                    ImGui.Begin("##logo", windowFlags | ImGuiWindowFlags.NoBackground);
                    ImGui.Image(_logoImGuiId, new Vector2(logoW, logoH));
                    ImGui.End();
                }
                else
                {
                    // Fallback text logo at the same spot.
                    ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2((size.X - 200f) / 2f, logoY + 10f)), ImGuiCond.Always);
                    ImGui.SetNextWindowSize(new Vector2(200, 60), ImGuiCond.Always);
                    ImGui.Begin("##logo", windowFlags | ImGuiWindowFlags.NoBackground);
                    ImGui.SetWindowFontScale(2.4f);
                    var titlePos = ImGui.GetCursorScreenPos();
                    var titleFont = ImGui.GetFont();
                    float titleSize = ImGui.GetFontSize();
                    uint shadowCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.55f));
                    uint whiteCol = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
                    var titleDraw = ImGui.GetWindowDrawList();
                    titleDraw.AddText(titleFont, titleSize, titlePos + new Vector2(3, 3), shadowCol, "Cubuild");
                    titleDraw.AddText(titleFont, titleSize, titlePos, whiteCol, "Cubuild");
                    ImGui.SetWindowFontScale(1f);
                    ImGui.End();
                }

                // Buttons hang lower, in the classic vertical column.
                float titleW = Math.Max(1f, Math.Min(220f, size.X - 24f));
                float titleH = Math.Max(1f, Math.Min(292f, size.Y - logoH - 60f));
                float titleY = UiLayout.Snap(Math.Clamp(Math.Max(logoY + logoH + 16f, size.Y / 4f + 72f),
                    12f, Math.Max(12f, size.Y - titleH - 12f)));
                float titleButtonW = Math.Max(1f, titleW - 20f);
                float titleButtonH = Math.Clamp((titleH - 48f) / 5f, 20f, 34f);
                float titleGap = Math.Max(2f, (titleH - titleButtonH * 5f - 48f) / 4f);
                ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2((size.X - titleW) / 2f, titleY)), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(titleW, titleH), ImGuiCond.Always);
                ImGui.Begin("##title", windowFlags);
                if (ImGui.Button("Singleplayer", new Vector2(titleButtonW, titleButtonH)))
                {
                    m.Screen = GameScreen.WorldSelect;
                    _menuBuffersInitialized = false;
                }
                ImGui.Dummy(new Vector2(0, titleGap));
                ImGui.BeginDisabled();
                if (ImGui.Button("Multiplayer", new Vector2(titleButtonW, titleButtonH)))
                {
                    m.Screen = GameScreen.Multiplayer;
                    _menuBuffersInitialized = false;
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip("Multiplayer is temporarily unavailable in this build.");
                ImGui.EndDisabled();
                ImGui.Dummy(new Vector2(0, titleGap));
                if (ImGui.Button("Custom Blocks", new Vector2(titleButtonW, titleButtonH)))
                {
                    m.CustomBlockError = "";
                    m.Screen = GameScreen.CustomBlocks;
                }
                ImGui.Dummy(new Vector2(0, titleGap));
                if (ImGui.Button("Settings", new Vector2(titleButtonW, titleButtonH)))
                {
                    m.Screen = GameScreen.Settings;
                    m.SettingsReturnTo = GameScreen.Title;
                    m.SettingsOpen = true;
                    m.SelectedCullingMode = GetCullingMode();
                    _menuBuffersInitialized = false;
                }
                ImGui.Dummy(new Vector2(0, titleGap));
                if (ImGui.Button("Quit", new Vector2(titleButtonW, titleButtonH))) m.QuitClicked = true;
                ImGui.End();
            }
            else if (m.Screen == GameScreen.CustomBlocks)
            {
                DrawCustomBlocksScreen(m, size, windowFlags);
            }
            else if (m.Screen == GameScreen.CustomBlockEditor)
            {
                DrawCustomBlockEditor(m, size, windowFlags);
            }
            else if (m.Screen == GameScreen.CreateWorld)
            {
                float createW = Math.Max(1f, Math.Min(300f, size.X - 24f));
                float createH = Math.Max(1f, Math.Min(270f, size.Y - 24f));
                ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(createW, createH), 12f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(createW, createH), ImGuiCond.Always);
                ImGui.Begin("##createworld", windowFlags);
                ImGui.Text("Create World");
                ImGui.Spacing();
                if (!_menuBuffersInitialized)
                {
                    WriteBuffer(_worldNameBuffer, m.WorldName);
                    WriteBuffer(_seedBuffer, m.SeedInput);
                    _menuBuffersInitialized = true;
                }
                ImGui.InputText("World name", _worldNameBuffer, (uint)_worldNameBuffer.Length);
                m.WorldName = ReadBuffer(_worldNameBuffer);
                ImGui.InputText("Seed (optional)", _seedBuffer, (uint)_seedBuffer.Length);
                m.SeedInput = ReadBuffer(_seedBuffer);
                ImGui.Spacing();
                ImGui.Text("Mode");
                if (ImGui.RadioButton("Creative", m.SelectedMode == GameMode.Creative))
                {
                    m.SelectedMode = GameMode.Creative;
                }
                ImGui.SameLine();
                if (ImGui.RadioButton("Survival", m.SelectedMode == GameMode.Survival))
                {
                    m.SelectedMode = GameMode.Survival;
                }
                ImGui.Spacing();
                if (ImGui.Button("Create World", new Vector2(Math.Max(1f, ImGui.GetContentRegionAvail().X), 34)))
                {
                    m.CreateWorldClicked = true;
                }
                ImGui.Spacing();
                if (ImGui.Button("Back", new Vector2(Math.Max(1f, ImGui.GetContentRegionAvail().X), 28))) m.Screen = GameScreen.WorldSelect;
                ImGui.End();
            }
            else if (m.Screen == GameScreen.WorldSelect)
            {
                // World list screen: all saved worlds, each with load / rename / delete buttons,
                // plus a "Create New World" button and a Back arrow to the title.
                int count = m.SavedWorlds.Count;
                float winW = Math.Max(1f, Math.Min(420f, size.X - 24f));
                bool compactRows = winW < 360f;
                float rowH = compactRows ? 96f : 36f;
                float errorH = string.IsNullOrWhiteSpace(m.WorldLoadError) ? 0f : 54f;
                float contentH = Math.Max(140f, 80f + count * rowH + 70f + errorH);
                float winH = Math.Max(1f, Math.Min(contentH, size.Y - 24f));
                ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(winW, winH), 12f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
                ImGui.Begin("##worldselect", windowFlags & ~ImGuiWindowFlags.NoScrollbar & ~ImGuiWindowFlags.NoScrollWithMouse);
                ImGui.SetWindowFontScale(1.3f);
                ImGui.Text("Select World");
                ImGui.SetWindowFontScale(1f);
                if (!string.IsNullOrWhiteSpace(m.WorldLoadError))
                {
                    ImGui.TextWrapped(m.WorldLoadError);
                    ImGui.Spacing();
                }
                ImGui.Spacing();

                if (count == 0)
                {
                    ImGui.TextColored(new Vector4(0.55f, 0.55f, 0.55f, 1f), "No saved worlds yet.");
                    ImGui.Spacing();
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        string worldName = m.SavedWorlds[i];
                        ImGui.PushID(i);
                        // World name button â€” clicking loads the world.
                        float rowWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
                        float nameWidth = compactRows ? rowWidth : Math.Max(1f, rowWidth - 136f);
                        if (ImGui.Button(worldName, new Vector2(nameWidth, 28)))
                        {
                            m.SelectedWorldIndex = i;
                            m.LoadWorldClicked = true;
                        }
                        if (!compactRows) ImGui.SameLine();
                        if (ImGui.Button("Rename", new Vector2(60, 28)))
                        {
                            m.RenameWorldIndex = i;
                            m.RenameTarget = worldName;
                            m.RenameWorldClicked = false; // not committed yet â€” wait for the rename popup
                        }
                        if (!compactRows) ImGui.SameLine();
                        if (ImGui.Button("Delete", new Vector2(60, 28)))
                        {
                            m.DeleteWorldIndex = i;
                            m.DeleteWorldClicked = true;
                        }
                        ImGui.PopID();
                    }
                    ImGui.Spacing();
                }

                // Create New World button
                ImGui.Separator();
                ImGui.Spacing();
                float footerGap = ImGui.GetStyle().ItemSpacing.X;
                float footerWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
                float footerButtonWidth = Math.Max(1f, (footerWidth - footerGap) * 0.5f);
                if (ImGui.Button("Create New World", new Vector2(footerButtonWidth, 32)))
                {
                    m.Screen = GameScreen.CreateWorld;
                    _menuBuffersInitialized = false;
                }
                ImGui.SameLine();
                if (ImGui.Button("Back to Title", new Vector2(footerButtonWidth, 32))) m.Screen = GameScreen.Title;
                ImGui.End();

                // Rename popup (renders as a small modal-style window when a world is being renamed).
                if (m.RenameWorldIndex >= 0 && m.RenameWorldIndex < count)
                {
                    float renameW = Math.Max(1f, Math.Min(280f, size.X - 24f));
                    float renameH = Math.Max(1f, Math.Min(120f, size.Y - 24f));
                    ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(renameW, renameH), 12f), ImGuiCond.Always);
                    ImGui.SetNextWindowSize(new Vector2(renameW, renameH), ImGuiCond.Always);
                    if (!_renameBufferInit) ImGui.SetNextWindowFocus();
                    ImGui.Begin("##renameworld", ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse);
                    ImGui.Text($"Rename '{m.SavedWorlds[m.RenameWorldIndex]}'");
                    if (!_renameBufferInit)
                    {
                        WriteBuffer(_renameBuffer, m.RenameTarget);
                        _renameBufferInit = true;
                        ImGui.SetKeyboardFocusHere();
                    }
                    ImGui.InputText("New name", _renameBuffer, (uint)_renameBuffer.Length);
                    m.RenameTarget = ReadBuffer(_renameBuffer);
                    ImGui.Spacing();
                    if (ImGui.Button("OK", new Vector2(80, 28)))
                    {
                        m.RenameWorldClicked = true;
                        m.RenameWorldIndex = -1;
                        _renameBufferInit = false;
                    }
                    ImGui.SameLine();
                    if (ImGui.Button("Cancel", new Vector2(80, 28)))
                    {
                        m.RenameWorldIndex = -1;
                        _renameBufferInit = false;
                    }
                    ImGui.End();
                }
                else
                {
                    _renameBufferInit = false;
                }
            }
            else if (m.Screen == GameScreen.Multiplayer)
            {
                float multiW = Math.Max(1f, Math.Min(340f, size.X - 24f));
                float multiH = Math.Max(1f, Math.Min(300f, size.Y - 24f));
                ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(multiW, multiH), 12f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(multiW, multiH), ImGuiCond.Always);
                ImGui.Begin("##multiplayer", windowFlags);
                ImGui.Text("Multiplayer");
                ImGui.Spacing();
                ImGui.TextWrapped("Host a game for friends to join, or connect to a host's IP.");
                ImGui.Spacing();
                if (!_menuBuffersInitialized)
                {
                    WriteBuffer(_hostPortBuffer, m.HostPort);
                    WriteBuffer(_joinAddressBuffer, m.JoinAddress);
                    _menuBuffersInitialized = true;
                }
                ImGui.InputText("Host port", _hostPortBuffer, (uint)_hostPortBuffer.Length);
                m.HostPort = ReadBuffer(_hostPortBuffer);
                float multiButtonWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
                if (ImGui.Button("Host Game", new Vector2(multiButtonWidth, 34)))
                {
                    m.HostGameClicked = true;
                }
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();
                ImGui.InputText("Server address", _joinAddressBuffer, (uint)_joinAddressBuffer.Length);
                m.JoinAddress = ReadBuffer(_joinAddressBuffer);
                if (ImGui.Button("Join Game", new Vector2(multiButtonWidth, 34)))
                {
                    m.JoinGameClicked = true;
                }
                if (!string.IsNullOrEmpty(_hud.MultiplayerError))
                {
                    ImGui.Spacing();
                    ImGui.TextColored(new Vector4(1f, 0.45f, 0.45f, 1f), _hud.MultiplayerError);
                    ImGui.Spacing();
                }
                ImGui.Spacing();
                if (ImGui.Button("Back", new Vector2(multiButtonWidth, 28))) m.MultiplayerBackClicked = true;
                ImGui.End();
            }
            else if (m.Screen == GameScreen.Paused)
            {
                float pauseW = Math.Max(1f, Math.Min(240f, size.X - 24f));
                float pauseH = Math.Max(1f, Math.Min(260f, size.Y - 24f));
                ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(pauseW, pauseH), 12f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(pauseW, pauseH), ImGuiCond.Always);
                ImGui.Begin("##paused", windowFlags);
                ImGui.SetWindowFontScale(1.6f);
                ImGui.TextColored(new Vector4(1f, 1f, 1f, 1f), "Paused");
                ImGui.SetWindowFontScale(1f);
                ImGui.Spacing();
                ImGui.Spacing();
                float pauseButtonWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
                if (ImGui.Button("Resume", new Vector2(pauseButtonWidth, 32))) m.ResumeClicked = true;
                ImGui.Spacing();
                if (ImGui.Button("Open to LAN", new Vector2(pauseButtonWidth, 32))) m.OpenToLanClicked = true;
                ImGui.Spacing();
                if (ImGui.Button("Settings", new Vector2(pauseButtonWidth, 32)))
                {
                    m.Screen = GameScreen.Settings;
                    m.SettingsReturnTo = GameScreen.Paused;
                    m.SettingsOpen = true;
                    m.SelectedCullingMode = GetCullingMode();
                    _menuBuffersInitialized = false;
                }
                ImGui.Spacing();
                if (ImGui.Button("Quit to Title", new Vector2(pauseButtonWidth, 32))) m.QuitToTitleClicked = true;
                if (!string.IsNullOrEmpty(_hud.NetStatus))
                {
                    ImGui.Spacing();
                    ImGui.TextColored(new Vector4(0.6f, 1f, 0.6f, 1f), _hud.NetStatus);
                }
                ImGui.End();
            }
            else if (m.Screen == GameScreen.Dead)
            {
                // Death screen text: the red gradient over the frozen camera was drawn above.
                string deathMessage = _hud.DeathCause switch
                {
                    DeathCause.DebugSelf => "Your heart gave out...",
                    DeathCause.Fall => "You fell from a high place...",
                    DeathCause.Mob => "A zombie got you...",
                    DeathCause.Suffocation => "You were crushed...",
                    DeathCause.Explosion => "You were blown up...",
                    _ => "You died...",
                };

                float deadW = Math.Max(1f, Math.Min(280f, size.X - 24f));
                float deadH = Math.Max(1f, Math.Min(180f, size.Y - 24f));
                ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(deadW, deadH), 12f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(deadW, deadH), ImGuiCond.Always);
                ImGui.Begin("##dead", windowFlags);
                ImGui.SetWindowFontScale(2.0f);
                ImGui.TextColored(new Vector4(0.9f, 0.25f, 0.25f, 1f), "You Died");
                ImGui.SetWindowFontScale(1f);
                ImGui.Spacing();
                ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), deathMessage);
                ImGui.Spacing();
                ImGui.Spacing();
                if (ImGui.Button("Respawn", new Vector2(Math.Max(1f, ImGui.GetContentRegionAvail().X), 34))) m.RespawnClicked = true;
                ImGui.End();
            }
            else if (m.Screen == GameScreen.Settings)
            {
                // Settings screen: culling mode (player choice), render distance, and mouse
                // sensitivity. Changes set flags on the MenuState; Program applies them next tick.
                float settingsW = Math.Max(1f, Math.Min(380f, size.X - 24f));
                float settingsH = Math.Max(1f, Math.Min(580f, size.Y - 24f));
                ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(settingsW, settingsH), 12f), ImGuiCond.Always);
                ImGui.SetNextWindowSize(new Vector2(settingsW, settingsH), ImGuiCond.Always);
                ImGui.Begin("##settings", windowFlags & ~ImGuiWindowFlags.NoScrollbar & ~ImGuiWindowFlags.NoScrollWithMouse);
                ImGui.SetWindowFontScale(1.6f);
                ImGui.TextColored(new Vector4(1f, 1f, 1f, 1f), "Settings");
                ImGui.SetWindowFontScale(1f);
                ImGui.Spacing();
                ImGui.Spacing();

                // ---- Frustum culling mode ----
                ImGui.TextColored(new Vector4(0.85f, 0.85f, 0.85f, 1f), "Frustum Culling");
                ImGui.Spacing();
                if (ImGui.RadioButton("Auto (recommended)", m.SelectedCullingMode == CullingMode.Auto))
                {
                    m.SelectedCullingMode = CullingMode.Auto;
                    m.CullingModeChanged = true;
                }
                if (ImGui.RadioButton("CPU (most compatible)", m.SelectedCullingMode == CullingMode.Cpu))
                {
                    m.SelectedCullingMode = CullingMode.Cpu;
                    m.CullingModeChanged = true;
                }
                if (ImGui.RadioButton("GPU (fastest, needs support)", m.SelectedCullingMode == CullingMode.Gpu))
                {
                    m.SelectedCullingMode = CullingMode.Gpu;
                    m.CullingModeChanged = true;
                }
                ImGui.Spacing();
                if (!_gpuCullSupported)
                {
                    ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1f), "GPU culling not supported on this device");
                }
                ImGui.TextWrapped("HZB occlusion runs only in explicit GPU mode. Auto stays frustum-only (including D3D11).");
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                // ---- Render distance ----
                ImGui.TextColored(new Vector4(0.85f, 0.85f, 0.85f, 1f), "Render Distance");
                ImGui.Spacing();
                // Order must match Program.RenderDistances / RenderDistanceNames (index-addressed).
                string[] rdNames = { "Extreme (32)", "Far (16)", "Normal (8)", "Short (4)", "Tiny (2)" };
                for (int i = 0; i < rdNames.Length; i++)
                {
                    if (ImGui.RadioButton(rdNames[i], m.SelectedRenderDistance == i))
                    {
                        m.SelectedRenderDistance = i;
                        m.RenderDistanceChanged = true;
                    }
                }
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                // ---- Resolution scale ----
                ImGui.TextColored(new Vector4(0.85f, 0.85f, 0.85f, 1f), "Resolution Scale");
                ImGui.Spacing();
                string[] rsNames = { "100%", "75%", "50%", "25%" };
                float[] rsValues = { 1f, 0.75f, 0.5f, 0.25f };
                for (int i = 0; i < rsNames.Length; i++)
                {
                    if (ImGui.RadioButton(rsNames[i], Math.Abs(m.SelectedResolutionScale - rsValues[i]) < 0.01f))
                    {
                        m.SelectedResolutionScale = rsValues[i];
                        m.ResolutionScaleChanged = true;
                    }
                }
                ImGui.Spacing();
                ImGui.TextColored(new Vector4(0.7f, 0.7f, 0.7f, 1f),
                    "Lower = faster on weak GPUs");
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                // ---- Low-res filter (only matters when scale < 100%) ----
                ImGui.TextColored(new Vector4(0.85f, 0.85f, 0.85f, 1f), "Low-Res Filter");
                ImGui.Spacing();
                if (ImGui.RadioButton("Smooth", !m.SelectedPixelatedUpscale))
                {
                    m.SelectedPixelatedUpscale = false;
                    m.PixelFilterChanged = true;
                }
                if (ImGui.RadioButton("Blocky", m.SelectedPixelatedUpscale))
                {
                    m.SelectedPixelatedUpscale = true;
                    m.PixelFilterChanged = true;
                }
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                bool fancyReflections = m.SelectedFancyReflections;
                if (ImGui.Checkbox("Fancy Reflections", ref fancyReflections))
                {
                    m.SelectedFancyReflections = fancyReflections;
                    m.FancyReflectionsChanged = true;
                }
                ImGui.TextWrapped("Prototype: higher-cost screen-space reflections. Planar-camera rendering is staged; up to 3 visible faces receive extra taps, with all other faces using the cheaper pixelated fallback.");
                ImGui.Spacing();

                bool advancedDisco = m.SelectedAdvancedDiscoMechanics;
                if (ImGui.Checkbox("Advanced Disco Mechanics", ref advancedDisco))
                {
                    m.SelectedAdvancedDiscoMechanics = advancedDisco;
                    m.AdvancedDiscoMechanicsChanged = true;
                }
                ImGui.Spacing();
                ImGui.Separator();
                ImGui.Spacing();

                // ---- Mouse sensitivity ----
                ImGui.TextColored(new Vector4(0.85f, 0.85f, 0.85f, 1f), $"Mouse Sensitivity ({m.SelectedMouseSensitivity:0.00})");
                float sens = m.SelectedMouseSensitivity;
                if (ImGui.SliderFloat("##sensitivity", ref sens, 0.05f, 2.0f, "%.2f"))
                {
                    m.SelectedMouseSensitivity = sens;
                    m.MouseSensitivityChanged = true;
                }

                ImGui.Spacing();
                ImGui.Spacing();
                if (ImGui.Button("Back", new Vector2(200, 34))) m.SettingsBackClicked = true;
                ImGui.End();
            }
        }

        private void DrawCustomBlocksScreen(MenuState m, Vector2 size, ImGuiWindowFlags windowFlags)
        {
            float winW = Math.Max(1f, Math.Min(600f, size.X - 24f));
            float winH = Math.Max(1f, Math.Min(600f, size.Y - 24f));
            ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(winW, winH), 12f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGui.Begin("##customblocks", windowFlags & ~ImGuiWindowFlags.NoScrollbar & ~ImGuiWindowFlags.NoScrollWithMouse);
            ImGui.SetWindowFontScale(1.35f); ImGui.Text("Custom Blocks"); ImGui.SetWindowFontScale(1f);
            ImGui.TextWrapped("Create your own blocks and edit them in place. Click a block below to open it.");
            if (!string.IsNullOrWhiteSpace(m.CustomBlockNotice)) ImGui.TextColored(new Vector4(0.35f, 0.9f, 0.45f, 1f), m.CustomBlockNotice);
            if (!string.IsNullOrWhiteSpace(m.CustomBlockError)) ImGui.TextWrapped(m.CustomBlockError);
            ImGui.Separator();
            var records = CustomBlockStore.Records;
            ImGui.BeginChild("##customblocklist", new Vector2(0, Math.Max(100f, winH - 210f)), true);
            if (records.Count == 0) ImGui.TextDisabled("No custom blocks yet.");
            for (int i = 0; i < records.Count; i++)
            {
                ImGui.PushID(i);
                int blockId = BlockRegistry.StockCount + i;
                bool hasIcon = blockId >= 0 && blockId < BlockRegistry.Count
                    && _blockIconUv != null && blockId < _blockIconUv.Length
                    && _iconImGuiId != IntPtr.Zero;
                if (hasIcon)
                {
                    var uv = _blockIconUv[blockId];
                    if (ImGui.ImageButton("##customblockicon", _iconImGuiId, new Vector2(48, 48),
                            new Vector2(uv.X, uv.Y), new Vector2(uv.X + uv.Z, uv.Y + uv.W),
                            Vector4.Zero, Vector4.One))
                    {
                        BeginCustomBlockEdit();
                        _customBlockBuffersInitialized = false;
                        m.EditCustomBlockClicked = true;
                        m.CustomBlockEditIndex = i;
                    }
                    ImGui.SameLine();
                }
                ImGui.Text($"{i + 1}. {records[i].DisplayName}");
                ImGui.SameLine();
                if (ImGui.SmallButton("Edit")) { BeginCustomBlockEdit(); _customBlockBuffersInitialized = false; m.EditCustomBlockClicked = true; m.CustomBlockEditIndex = i; }
                ImGui.PopID();
            }
            ImGui.EndChild();
            float listButtonWidth = Math.Min(220f, Math.Max(90f, (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f));
            if (records.Count >= CustomBlockStore.Capacity)
                ImGui.TextDisabled($"Limit reached ({CustomBlockStore.Capacity}) for this stock pack.");
            else if (ImGui.Button("Add Block", new Vector2(listButtonWidth, 36)))
            {
                m.CustomBlockError = ""; m.CustomBlockDisplayName = "";
                m.CustomBlockPixels = CreateEditorDefaultPixels();
                m.CustomBlockFacePixels = Enumerable.Range(0, CustomBlockStore.FaceCount)
                    .Select(_ => CreateEditorDefaultPixels()).ToArray();
                m.CustomBlockSelectedFace = 0; m.CustomBlockPreviewYaw = 0.65f; m.CustomBlockPreviewPitch = -0.35f;
                m.CustomBlockPixels = m.CustomBlockFacePixels[0];
                m.CustomBlockEditIndex = -1;
                m.CustomBlockSolid = true; m.CustomBlockOpaque = true; m.CustomBlockGravity = false;
                m.CustomBlockLightEmission = 0; m.CustomBlockInventory = true; m.CustomBlockPlaceable = true;
                m.CustomBlockHardness = 1f; m.CustomBlockAutoMapColor = true; m.CustomBlockMapColor = 0xFFAAAAAA;
                m.CustomBlockBrushColor = new Vector4(0.3f, 0.58f, 0.88f, 1f);
                m.CustomBlockTool = 0; BeginCustomBlockEdit();
                _customBlockBuffersInitialized = false; m.Screen = GameScreen.CustomBlockEditor;
            }
            ImGui.SameLine();
            if (ImGui.Button("Back to Title", new Vector2(listButtonWidth, 36)))
            { m.CustomBlockError = ""; m.CustomBlockNotice = ""; m.Screen = GameScreen.Title; }
            ImGui.End();
        }

        private void DrawCustomBlockEditor(MenuState m, Vector2 size, ImGuiWindowFlags windowFlags)
        {
            const float margin = 10f;
            float winW = Math.Max(1f, size.X - margin * 2f);
            float winH = Math.Max(1f, size.Y - margin * 2f);
            ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2(margin, margin)), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGuiWindowFlags editorFlags = windowFlags & ~ImGuiWindowFlags.NoScrollbar & ~ImGuiWindowFlags.NoScrollWithMouse;
            ImGui.Begin("##customblockeditor", editorFlags);
            bool editing = m.CustomBlockEditIndex >= 0;
            var windowDraw = ImGui.GetWindowDrawList();
            windowDraw.AddRectFilled(ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize(), 0xF0181D23, 6f);
            ImGui.SetWindowFontScale(1.2f);
            ImGui.Text(editing ? "Edit Custom Block" : "Create Custom Block");
            ImGui.SetWindowFontScale(1f);
            if (!_customBlockBuffersInitialized)
            {
                WriteBuffer(_customBlockNameBuffer, m.CustomBlockDisplayName);
                _customBlockBuffersInitialized = true;
            }
            ImGui.SetNextItemWidth(Math.Min(360f, ImGui.GetContentRegionAvail().X));
            ImGui.InputText("Display name", _customBlockNameBuffer, (uint)_customBlockNameBuffer.Length);
            m.CustomBlockDisplayName = ReadBuffer(_customBlockNameBuffer);

            string[] faceNames = { "Top (+Y)", "Bottom (-Y)", "East (+X)", "West (-X)", "South (+Z)", "North (-Z)" };
            float gap = ImGui.GetStyle().ItemSpacing.X;
            float availableWidth = ImGui.GetContentRegionAvail().X;
            // Sidebars scale with the viewport; they stop shrinking at readable widths, and if
            // the center preview would get too narrow the whole editor switches to a vertical,
            // scrollable stack instead of letting the three columns bunch together.
            float leftWidth = Math.Clamp(availableWidth * 0.26f, 240f, 360f);
            float rightWidth = Math.Clamp(availableWidth * 0.26f, 250f, 370f);
            float centerWidth = availableWidth - leftWidth - rightWidth - gap * 2f;
            bool narrow = centerWidth < 260f;
            if (!narrow)
            {
                // Keep a readable panel height instead of squeezing everything when the window is
                // short; the outer window scrolls if the total content is taller than the viewport.
                float mainHeight = Math.Max(380f, ImGui.GetContentRegionAvail().Y - 54f);
                DrawCustomBlockTexturePanel(m, faceNames, new Vector2(leftWidth, mainHeight));
                ImGui.SameLine(0f, gap);
                DrawCustomBlockPreviewPanel(m, faceNames, new Vector2(centerWidth, mainHeight));
                ImGui.SameLine(0f, gap);
                DrawCustomBlockPropertiesPanel(m, new Vector2(rightWidth, mainHeight));
            }
            else
            {
                // Narrow windows get one full-width column per tool group. The editor window
                // itself is scrollable so nothing is clipped or compressed into a sliver.
                float panelWidth = Math.Max(1f, ImGui.GetContentRegionAvail().X);
                float toolHeight = Math.Min(560f, Math.Max(420f, panelWidth * 0.75f));
                DrawCustomBlockTexturePanel(m, faceNames, new Vector2(panelWidth, toolHeight));
                float previewHeight = Math.Min(560f, Math.Max(340f, panelWidth * 0.95f));
                DrawCustomBlockPreviewPanel(m, faceNames, new Vector2(panelWidth, previewHeight));
                DrawCustomBlockPropertiesPanel(m, new Vector2(panelWidth, 360f));
                ImGui.Separator();
            }

            if (!string.IsNullOrWhiteSpace(m.CustomBlockError))
                ImGui.TextColored(new Vector4(1f, 0.4f, 0.3f, 1f), m.CustomBlockError);
            float actionWidth = Math.Min(190f, Math.Max(90f, (ImGui.GetContentRegionAvail().X - gap) * 0.5f));
            if (ImGui.Button(editing ? "Save Changes" : "Create Block", new Vector2(actionWidth, 36f)))
                m.CreateCustomBlockClicked = true;
            ImGui.SameLine();
            if (ImGui.Button("Cancel", new Vector2(actionWidth, 36f)))
            {
                m.CustomBlockError = "";
                m.CustomBlockEditIndex = -1;
                _customBlockBuffersInitialized = false;
                m.Screen = GameScreen.CustomBlocks;
            }
            ImGui.End();
        }

        private void DrawCustomBlockTexturePanel(MenuState m, string[] faceNames, Vector2 panelSize)
        {
            ImGui.BeginChild("##customblocktexturepanel", panelSize, true);
            ImGui.Text("Face texture · 16 × 16");
            ImGui.TextDisabled("Left drag paints · right drag erases");
            int columns = ImGui.GetContentRegionAvail().X < 310f ? 2 : 3;
            for (int face = 0; face < faceNames.Length; face++)
            {
                if (face > 0 && face % columns != 0) ImGui.SameLine();
                bool selected = face == m.CustomBlockSelectedFace;
                if (selected) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.12f, 0.42f, 0.58f, 1f));
                if (ImGui.SmallButton($"{faceNames[face]}##customface{face}") && !selected)
                {
                    m.CustomBlockSelectedFace = face;
                    m.CustomBlockPixels = m.CustomBlockFacePixels[face];
                    _customBlockUndo.Clear(); _customBlockRedo.Clear(); _customBlockStrokeActive = false;
                }
                if (selected) ImGui.PopStyleColor();
            }
            ImGui.TextDisabled($"Editing: {faceNames[m.CustomBlockSelectedFace]}");
            if (ImGui.RadioButton("Pencil", m.CustomBlockTool == 0)) m.CustomBlockTool = 0;
            ImGui.SameLine();
            if (ImGui.RadioButton("Fill", m.CustomBlockTool == 2)) m.CustomBlockTool = 2;
            ImGui.SameLine();
            if (ImGui.RadioButton("Eyedropper", m.CustomBlockTool == 3)) m.CustomBlockTool = 3;
            ImGui.Text("Brush color");
            ImGui.PushItemWidth(Math.Min(250f, ImGui.GetContentRegionAvail().X));
            ImGui.ColorPicker4("##brushcolor", ref m.CustomBlockBrushColor,
                ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreview
                | ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoSmallPreview);
            ImGui.PopItemWidth();

            float maxZoom = Math.Clamp(MathF.Floor((ImGui.GetContentRegionAvail().X - 16f) / 16f), 8f, 12f);
            float zoom = Math.Clamp(MathF.Round(m.CustomBlockZoom), 8f, maxZoom);
            ImGui.SetNextItemWidth(Math.Min(220f, ImGui.GetContentRegionAvail().X));
            if (maxZoom > 8f) ImGui.SliderFloat("Cell size", ref zoom, 8f, maxZoom, "%.0f px");
            else ImGui.TextDisabled("Cell size: 8 px");
            m.CustomBlockZoom = zoom;
            ImGui.Text("Pixel grid");
            Vector2 canvasPos = UiLayout.Snap(ImGui.GetCursorScreenPos());
            float cellSize = UiLayout.Snap(Math.Clamp(m.CustomBlockZoom, 8f, 12f)), canvasSize = cellSize * 16f;
            UiLayout.SetCursor(canvasPos);
            ImGui.InvisibleButton("##pixelcanvas", new Vector2(canvasSize, canvasSize),
                ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
            bool hovered = ImGui.IsItemHovered();
            bool active = ImGui.IsItemActive();
            Vector2 mouse = ImGui.GetIO().MousePos - canvasPos;
            int px = (int)(mouse.X / cellSize), py = (int)(mouse.Y / cellSize);
            bool inside = (uint)px < 16 && (uint)py < 16;
            if (hovered && inside && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
            {
                PushCustomBlockUndo(m.CustomBlockPixels);
                _customBlockStrokeActive = true;
                _customBlockLastPaintedPixel = -1;
                PaintCustomBlockLine(m, py * 16 + px, true);
            }
            else if (hovered && inside && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                int pixel = py * 16 + px;
                if (m.CustomBlockTool == 3)
                    m.CustomBlockBrushColor = ReadPixelColor(m.CustomBlockPixels, pixel);
                else
                {
                    PushCustomBlockUndo(m.CustomBlockPixels);
                    _customBlockStrokeActive = m.CustomBlockTool == 0;
                    _customBlockLastPaintedPixel = -1;
                    if (m.CustomBlockTool == 2) FloodFillCustomBlock(m.CustomBlockPixels, pixel, m.CustomBlockBrushColor);
                    else PaintCustomBlockLine(m, pixel, false);
                }
            }
            else if (active && hovered && inside && _customBlockStrokeActive)
            {
                if (ImGui.IsMouseDown(ImGuiMouseButton.Right)) PaintCustomBlockLine(m, py * 16 + px, true);
                else if (ImGui.IsMouseDown(ImGuiMouseButton.Left) && m.CustomBlockTool == 0)
                    PaintCustomBlockLine(m, py * 16 + px, false);
            }
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) && !ImGui.IsMouseDown(ImGuiMouseButton.Right)
                && (ImGui.IsMouseReleased(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Right)))
            {
                _customBlockStrokeActive = false;
                _customBlockLastPaintedPixel = -1;
            }

            var draw = ImGui.GetWindowDrawList();
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    int p = (y * 16 + x) * 4;
                    Vector2 a = canvasPos + new Vector2(x * cellSize, y * cellSize), b = a + new Vector2(cellSize, cellSize);
                    uint checker = ((x + y) & 1) == 0 ? 0xFFB7B7B7 : 0xFF777777;
                    draw.AddRectFilled(a, b, checker);
                    draw.AddRectFilled(a, b, ImGui.ColorConvertFloat4ToU32(new Vector4(m.CustomBlockPixels[p] / 255f,
                        m.CustomBlockPixels[p + 1] / 255f, m.CustomBlockPixels[p + 2] / 255f, m.CustomBlockPixels[p + 3] / 255f)));
                    draw.AddRect(a, b, 0x88333333);
                }
            draw.AddRect(canvasPos, canvasPos + new Vector2(canvasSize), 0xFF111820, 0f, 0, 1.5f);
            if (ImGui.Button("Undo") && _customBlockUndo.Count > 0)
            { PushCustomBlockSnapshot(_customBlockRedo, m.CustomBlockPixels); RestoreCustomBlockSnapshot(m.CustomBlockPixels, _customBlockUndo); }
            ImGui.SameLine();
            if (ImGui.Button("Redo") && _customBlockRedo.Count > 0)
            { PushCustomBlockSnapshot(_customBlockUndo, m.CustomBlockPixels); RestoreCustomBlockSnapshot(m.CustomBlockPixels, _customBlockRedo); }
            ImGui.SameLine();
            if (ImGui.Button("Clear texture"))
            { PushCustomBlockUndo(m.CustomBlockPixels); Array.Clear(m.CustomBlockPixels); }
            ImGui.EndChild();
        }

        private void DrawCustomBlockPreviewPanel(MenuState m, string[] faceNames, Vector2 panelSize)
        {
            ImGui.BeginChild("##customblockpreviewpanel", panelSize, true);
            ImGui.Text("Rotatable block preview");
            ImGui.TextDisabled("Middle drag rotates · left-click a visible face to edit");
            float side = Math.Max(1f, Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y - 4f));
            DrawCustomBlockCubePreview(m, faceNames, side);
            ImGui.EndChild();
        }

        private void DrawCustomBlockPropertiesPanel(MenuState m, Vector2 panelSize)
        {
            ImGui.BeginChild("##customblockproperties", panelSize, true);
            ImGui.Text("Block properties");
            ImGui.Separator();
            ImGui.Checkbox("Solid / collision", ref m.CustomBlockSolid);
            ImGui.Checkbox("Blocks light (opaque)", ref m.CustomBlockOpaque);
            ImGui.Checkbox("Gravity", ref m.CustomBlockGravity);
            ImGui.Checkbox("Visible in inventory", ref m.CustomBlockInventory);
            ImGui.Checkbox("Placeable", ref m.CustomBlockPlaceable);
            ImGui.SetNextItemWidth(Math.Min(260f, ImGui.GetContentRegionAvail().X));
            ImGui.SliderInt("Light emission", ref m.CustomBlockLightEmission, 0, 15);
            ImGui.SetNextItemWidth(Math.Min(260f, ImGui.GetContentRegionAvail().X));
            ImGui.SliderFloat("Hardness", ref m.CustomBlockHardness, 0.1f, 10f, "%.1f");
            ImGui.Checkbox("Auto map color from texture", ref m.CustomBlockAutoMapColor);
            if (!m.CustomBlockAutoMapColor)
            {
                Vector3 map = new((m.CustomBlockMapColor & 255) / 255f, ((m.CustomBlockMapColor >> 8) & 255) / 255f,
                    ((m.CustomBlockMapColor >> 16) & 255) / 255f);
                ImGui.SetNextItemWidth(Math.Min(250f, ImGui.GetContentRegionAvail().X));
                if (ImGui.ColorEdit3("Map color", ref map))
                    m.CustomBlockMapColor = 0xFF000000u | ((uint)(map.Z * 255) << 16) | ((uint)(map.Y * 255) << 8) | (uint)(map.X * 255);
            }
            ImGui.TextWrapped("Pixels below 50% alpha are cut out. Blocks-light controls lighting separately.");
            ImGui.EndChild();
        }

        private void DrawCustomBlockCubePreview(MenuState m, string[] faceNames, float size)
        {
            ImGui.BeginGroup();
            Vector2 origin = ImGui.GetCursorScreenPos();
            ImGui.InvisibleButton("##customblockcube", new Vector2(size, size),
                ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonMiddle);
            bool hovered = ImGui.IsItemHovered(), active = ImGui.IsItemActive();
            if (active && ImGui.IsMouseDown(ImGuiMouseButton.Middle)
                && ImGui.IsMouseDragging(ImGuiMouseButton.Middle, 2f))
            {
                Vector2 delta = ImGui.GetIO().MouseDelta;
                // "Grab the cube" orbit: dragging right rotates the near face right, dragging
                // down tips the near face down. Negating the raw deltas gives that natural feel.
                m.CustomBlockPreviewYaw -= delta.X * 0.012f;
                m.CustomBlockPreviewPitch = Math.Clamp(m.CustomBlockPreviewPitch - delta.Y * 0.012f, -1.35f, 1.35f);
            }

            Vector3[] unitCorners =
            {
                new(0,0,0), new(1,0,0), new(1,1,0), new(0,1,0),
                new(0,0,1), new(1,0,1), new(1,1,1), new(0,1,1),
            };
            Vector3 Rotate(Vector3 v)
            {
                float cy = MathF.Cos(m.CustomBlockPreviewYaw), sy = MathF.Sin(m.CustomBlockPreviewYaw);
                float cp = MathF.Cos(m.CustomBlockPreviewPitch), sp = MathF.Sin(m.CustomBlockPreviewPitch);
                float x = v.X * cy + v.Z * sy;
                float z = -v.X * sy + v.Z * cy;
                return new Vector3(x, v.Y * cp - z * sp, v.Y * sp + z * cp);
            }
            // A true perspective camera at -Z looking at the cube, matching the world renderer's
            // orientation. The old oblique shear distorted face proportions and disagreed with
            // the mesher's per-face UV axes.
            const float cameraDistance = 3.4f;
            Vector2 ProjectView(Vector3 p)
            {
                Vector3 r = Rotate(p - new Vector3(0.5f));
                float denom = MathF.Max(0.35f, cameraDistance + r.Z);
                return new Vector2(r.X / denom, -r.Y / denom);
            }
            float maxProjected = 0f;
            foreach (Vector3 corner in unitCorners)
            {
                Vector2 q = ProjectView(corner);
                maxProjected = MathF.Max(maxProjected, MathF.Max(MathF.Abs(q.X), MathF.Abs(q.Y)));
            }
            float projectionScale = size * 0.43f / MathF.Max(maxProjected, 1e-4f);
            Vector2 Project(Vector3 p)
            {
                Vector2 q = ProjectView(p);
                return origin + new Vector2(size * 0.5f + q.X * projectionScale, size * 0.5f + q.Y * projectionScale);
            }
            // These corner orders are the EXACT canonical orders the mesher produces from its
            // per-face u/v axes (Mesher.TryGetCubuildFaceAxes): corner 0 = (u0,v0), 1 = (u1,v0),
            // 2 = (u1,v1), 3 = (u0,v1). Copying them keeps every face's texture oriented exactly
            // as it is on a placed in-game block instead of mirrored/rotated per face.
            Vector3[][] corners =
            {
                new[] { new Vector3(0,1,1), new Vector3(1,1,1), new Vector3(1,1,0), new Vector3(0,1,0) }, // top +Y
                new[] { new Vector3(0,0,0), new Vector3(1,0,0), new Vector3(1,0,1), new Vector3(0,0,1) }, // bottom -Y
                new[] { new Vector3(1,1,1), new Vector3(1,1,0), new Vector3(1,0,0), new Vector3(1,0,1) }, // east +X
                new[] { new Vector3(0,1,0), new Vector3(0,1,1), new Vector3(0,0,1), new Vector3(0,0,0) }, // west -X
                new[] { new Vector3(0,1,1), new Vector3(1,1,1), new Vector3(1,0,1), new Vector3(0,0,1) }, // south +Z
                new[] { new Vector3(1,1,0), new Vector3(0,1,0), new Vector3(0,0,0), new Vector3(1,0,0) }, // north -Z
            };
            Vector3[] normals = { Vector3.UnitY, -Vector3.UnitY, Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ };
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(origin, origin + new Vector2(size), 0xFF20262D, 8f);
            draw.AddRect(origin, origin + new Vector2(size), 0xFF46515D, 8f, 0, 1f);
            // A low-contrast contact shadow grounds the block without affecting any texture data.
            draw.AddRectFilled(origin + new Vector2(size * 0.28f, size * 0.76f),
                origin + new Vector2(size * 0.72f, size * 0.84f), 0x40202A34, size * 0.06f);
            // Camera at -Z: a face is visible when its rotated normal points toward the camera.
            // Depth is the average view-space Z; larger is farther, so draw far-to-near.
            var order = Enumerable.Range(0, 6)
                .Select(face => (Face: face,
                    Depth: corners[face].Average(p => Rotate(p - new Vector3(0.5f)).Z),
                    Facing: -Rotate(normals[face]).Z))
                .Where(x => x.Facing > 0f).OrderByDescending(x => x.Depth).ToArray();
            var polygons = new Dictionary<int, Vector2[]>();
            // These are the same fixed face multipliers used by the block-icon renderer:
            // top 1.0, bottom 0.5, east/west 0.6, north/south 0.8.
            float[] faceShade = { 1.0f, 0.5f, 0.6f, 0.6f, 0.8f, 0.8f };
            foreach (var item in order)
            {
                int face = item.Face;
                Vector2[] poly = corners[face].Select(Project).ToArray();
                polygons[face] = poly;
                byte[] pixels = m.CustomBlockFacePixels[face];
                for (int y = 0; y < 16; y++)
                    for (int x = 0; x < 16; x++)
                    {
                        float u0 = x / 16f, u1 = (x + 1) / 16f, v0 = y / 16f, v1 = (y + 1) / 16f;
                        Vector2 Bilinear(float u, float v) => Vector2.Lerp(Vector2.Lerp(poly[0], poly[1], u), Vector2.Lerp(poly[3], poly[2], u), v);
                        Vector2 a = Bilinear(u0, v0), b = Bilinear(u1, v0), c = Bilinear(u1, v1), d = Bilinear(u0, v1);
                        int p = (y * 16 + x) * 4;
                        float alpha = pixels[p + 3] / 255f;
                        Vector4 checker = ((x + y) & 1) == 0 ? new Vector4(0.72f, 0.72f, 0.72f, 1f) : new Vector4(0.38f, 0.38f, 0.38f, 1f);
                        Vector4 color = Vector4.Lerp(checker,
                            new Vector4(pixels[p] / 255f, pixels[p + 1] / 255f, pixels[p + 2] / 255f, 1f), alpha);
                        color.X *= faceShade[face]; color.Y *= faceShade[face]; color.Z *= faceShade[face];
                        if (face == m.CustomBlockSelectedFace) color = Vector4.Lerp(color, new Vector4(0.25f, 0.8f, 1f, 1f), 0.12f);
                        draw.AddQuadFilled(a, b, c, d, ImGui.ColorConvertFloat4ToU32(color));
                    }
                draw.AddQuad(poly[0], poly[1], poly[2], poly[3], face == m.CustomBlockSelectedFace ? 0xFF38C9FF : 0xFF10151B, face == m.CustomBlockSelectedFace ? 2.5f : 1.4f);
            }

            if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                Vector2 mouse = ImGui.GetIO().MousePos;
                for (int i = order.Length - 1; i >= 0; i--)
                {
                    int face = order[i].Face;
                    if (polygons.TryGetValue(face, out var poly) && PointInPolygon(mouse, poly))
                    {
                        m.CustomBlockSelectedFace = face;
                        m.CustomBlockPixels = m.CustomBlockFacePixels[face];
                        _customBlockUndo.Clear(); _customBlockRedo.Clear(); _customBlockStrokeActive = false;
                        break;
                    }
                }
            }
            draw.AddText(origin + new Vector2(8f, size - 22f), 0xFFE0E7EF, faceNames[m.CustomBlockSelectedFace]);
            ImGui.EndGroup();
        }

        private void PaintCustomBlockLine(MenuState m, int pixel, bool forceErase)
        {
            int previous = _customBlockLastPaintedPixel;
            if (previous < 0)
            {
                PaintCustomBlockPixel(m, pixel, forceErase);
                return;
            }

            int x0 = previous % 16, y0 = previous / 16;
            int x1 = pixel % 16, y1 = pixel / 16;
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
            int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
            int error = dx + dy;
            while (true)
            {
                PaintCustomBlockPixel(m, y0 * 16 + x0, forceErase);
                if (x0 == x1 && y0 == y1) break;
                int twiceError = 2 * error;
                if (twiceError >= dy) { error += dy; x0 += sx; }
                if (twiceError <= dx) { error += dx; y0 += sy; }
            }
        }

        private static bool PointInPolygon(Vector2 point, Vector2[] polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                Vector2 a = polygon[i], b = polygon[j];
                if ((a.Y > point.Y) != (b.Y > point.Y)
                    && point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            }
            return inside;
        }

        private void BeginCustomBlockEdit() { _customBlockUndo.Clear(); _customBlockRedo.Clear(); _customBlockStrokeActive = false; }

        private void PushCustomBlockUndo(byte[] pixels)
        {
            PushCustomBlockSnapshot(_customBlockUndo, pixels);
            _customBlockRedo.Clear();
        }

        private static void PushCustomBlockSnapshot(List<byte[]> stack, byte[] pixels)
        {
            stack.Add((byte[])pixels.Clone());
            if (stack.Count > 64) stack.RemoveAt(0);
        }

        private static void RestoreCustomBlockSnapshot(byte[] target, List<byte[]> stack)
        {
            byte[] snapshot = stack[^1]; stack.RemoveAt(stack.Count - 1); Buffer.BlockCopy(snapshot, 0, target, 0, CustomBlockStore.PixelBytes);
        }

        private void PaintCustomBlockPixel(MenuState m, int pixel, bool forceErase = false)
        {
            if (pixel == _customBlockLastPaintedPixel) return;
            _customBlockLastPaintedPixel = pixel;
            int p = pixel * 4;
            if (forceErase) { Array.Clear(m.CustomBlockPixels, p, 4); return; }
            m.CustomBlockPixels[p] = (byte)Math.Clamp((int)(m.CustomBlockBrushColor.X * 255f + 0.5f), 0, 255);
            m.CustomBlockPixels[p + 1] = (byte)Math.Clamp((int)(m.CustomBlockBrushColor.Y * 255f + 0.5f), 0, 255);
            m.CustomBlockPixels[p + 2] = (byte)Math.Clamp((int)(m.CustomBlockBrushColor.Z * 255f + 0.5f), 0, 255);
            m.CustomBlockPixels[p + 3] = (byte)Math.Clamp((int)(m.CustomBlockBrushColor.W * 255f + 0.5f), 0, 255);
        }

        private static Vector4 ReadPixelColor(byte[] pixels, int pixel)
        {
            int p = pixel * 4; return new Vector4(pixels[p] / 255f, pixels[p + 1] / 255f, pixels[p + 2] / 255f, pixels[p + 3] / 255f);
        }

        private static void FloodFillCustomBlock(byte[] pixels, int start, Vector4 color)
        {
            int startOffset = start * 4;
            byte r = pixels[startOffset], g = pixels[startOffset + 1], b = pixels[startOffset + 2], a = pixels[startOffset + 3];
            byte nr = (byte)Math.Clamp((int)(color.X * 255f + 0.5f), 0, 255), ng = (byte)Math.Clamp((int)(color.Y * 255f + 0.5f), 0, 255);
            byte nb = (byte)Math.Clamp((int)(color.Z * 255f + 0.5f), 0, 255), na = (byte)Math.Clamp((int)(color.W * 255f + 0.5f), 0, 255);
            if (r == nr && g == ng && b == nb && a == na) return;
            var queue = new Queue<int>(); var seen = new bool[256]; queue.Enqueue(start); seen[start] = true;
            while (queue.Count > 0)
            {
                int px = queue.Dequeue(), p = px * 4;
                if (pixels[p] != r || pixels[p + 1] != g || pixels[p + 2] != b || pixels[p + 3] != a) continue;
                pixels[p] = nr; pixels[p + 1] = ng; pixels[p + 2] = nb; pixels[p + 3] = na;
                int x = px % 16, y = px / 16;
                if (x > 0) Enqueue(px - 1); if (x < 15) Enqueue(px + 1); if (y > 0) Enqueue(px - 16); if (y < 15) Enqueue(px + 16);
            }
            void Enqueue(int pixel) { if (!seen[pixel]) { seen[pixel] = true; queue.Enqueue(pixel); } }
        }

        private static byte[] CreateEditorDefaultPixels()
        {
            var pixels = new byte[CustomBlockStore.PixelBytes];
            for (int i = 0; i < 256; i++)
            {
                pixels[i * 4] = 120; pixels[i * 4 + 1] = 170; pixels[i * 4 + 2] = 220; pixels[i * 4 + 3] = 255;
            }
            return pixels;
        }

        private void DrawChatCommandWindow(Vector2 displaySize)
        {
            float width = Math.Max(1f, Math.Min(560f, displaySize.X - 32f));
            ImGui.SetNextWindowPos(UiLayout.Snap(new Vector2(16f, Math.Max(16f, displaySize.Y - 142f))), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(width, 0f), ImGuiCond.Always);
            if (_chatFocusRequested) ImGui.SetNextWindowFocus();
            ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.025f, 0.035f, 0.045f, 0.92f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 9f));
            ImGui.Begin("##chat-command", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);

            ImGui.Text("Command");
            if (_chatFocusRequested)
            {
                ImGui.SetKeyboardFocusHere();
            }
            bool submitted = ImGui.InputText("##chat-command-input", _chatCommandBuffer,
                (uint)_chatCommandBuffer.Length, ImGuiInputTextFlags.EnterReturnsTrue);
            _chatFocusRequested = false;
            ImGui.TextDisabled("Enter submits  |  Escape closes  |  /tp x y z  (use ~ for terrain height)");
            if (!string.IsNullOrEmpty(_hud.ChatResult))
            {
                var resultColor = _hud.ChatResultIsError
                    ? new Vector4(1f, 0.45f, 0.40f, 1f)
                    : new Vector4(0.55f, 0.9f, 0.62f, 1f);
                ImGui.TextColored(resultColor, _hud.ChatResult);
            }

            ImGui.End();
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();

            // Enter also opens the window. Ignore its first-frame InputText return so opening
            // chat cannot submit an empty command.
            if (_hud.ChatJustOpened)
            {
                _chatFocusRequested = true;
            }
            else if (submitted)
            {
                _chatCommands.Enqueue(ReadBuffer(_chatCommandBuffer));
                WriteBuffer(_chatCommandBuffer, string.Empty);
                _chatFocusRequested = true;
            }
        }

        // Copies a string into a null-terminated byte buffer for ImGui.InputText.
        private static void WriteBuffer(byte[] buffer, string value)
        {
            Array.Clear(buffer, 0, buffer.Length);
            if (string.IsNullOrEmpty(value)) return;
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            int n = Math.Min(bytes.Length, buffer.Length - 1);
            Array.Copy(bytes, buffer, n);
        }

        // Reads a null-terminated byte buffer back into a string. Never throws - a malformed or
        // truncated UTF-8 buffer (ImGui can leave partial sequences at the end) falls back to a
        // lossy decode instead of crashing the game.
        private static string ReadBuffer(byte[] buffer)
        {
            try
            {
                int end = Array.IndexOf(buffer, (byte)0);
                if (end < 0) end = buffer.Length;
                return System.Text.Encoding.UTF8.GetString(buffer, 0, end);
            }
            catch
            {
                try
                {
                    // Lossy ASCII fallback: replace any byte >= 128 with '?'.
                    int end = Array.IndexOf(buffer, (byte)0);
                    if (end < 0) end = buffer.Length;
                    var sb = new System.Text.StringBuilder(end);
                    for (int i = 0; i < end; i++)
                    {
                        byte b = buffer[i];
                        sb.Append(b < 128 && b > 0 ? (char)b : '?');
                    }
                    return sb.ToString();
                }
                catch
                {
                    return "";
                }
            }
        }

        // Loading screen: a centered phase label with a per-phase progress bar and a total bar.
        // The world renders normally behind it (it fills in as chunks generate), so the player
        // sees the terrain assembling before they're dropped in.
        private void DrawLoadingScreen(MenuState m, Vector2 size)
        {
            // Stone-tiled background (matches the underground theme of world loading); the title
            // screen keeps its dirt background via the default parameter.
            DrawDirtBackground(size, "stone");

            ImGuiWindowFlags windowFlags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoScrollWithMouse;

            float winW = Math.Max(1f, Math.Min(360f, size.X - 24f));
            float winH = Math.Max(1f, Math.Min(120f, size.Y - 24f));
            ImGui.SetNextWindowPos(UiLayout.Center(size, new Vector2(winW, winH), 12f), ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(winW, winH), ImGuiCond.Always);
            ImGui.Begin("##loading", windowFlags);

            ImGui.SetWindowFontScale(1.6f);
            ImGui.Text("Building World...");
            ImGui.SetWindowFontScale(1f);
            ImGui.Dummy(new Vector2(0, 8));

            ImGui.Text(m.LoadingPhase);
            ImGui.ProgressBar(m.LoadingPhaseProgress, new Vector2(winW - 40f, 16f));

            ImGui.Dummy(new Vector2(0, 8));
            ImGui.Text("Overall progress");
            ImGui.ProgressBar(m.LoadingTotalProgress, new Vector2(winW - 40f, 16f));

            ImGui.End();
        }

        private void BuildHudUi()
        {
            var io = ImGui.GetIO();
            var displaySize = io.DisplaySize;
            var drawList = ImGui.GetForegroundDrawList();
            PushUiTheme();

            // Menus (title / create world / paused) take over the whole screen; the gameplay HUD
            // below only draws while actually playing.
            var menu = _hud.Menu;
            bool playing = menu == null || menu.Screen == GameScreen.Playing;
            if (!playing)
            {
                DrawMenu();
                PopUiTheme();
                return;
            }

            // Crosshair is drawn in Render() as an invert-blend pass BEFORE the UI (see
            // DrawCrosshair), so it never paints over menu windows and always inverts the world.

            // The targeted block face highlight is drawn as a depth-tested 3D quad in Render(),
            // not here, so that blocks in front of it occlude it correctly.

            // Hotbar - uses the Cubuild.html GUI frame texture (169x16, 10 slots of 16px + 1px
            // gap) at 3x scale (507x48 on screen, 48px slots / 3px gaps). The selected slot gets
            // the 18x18 yellow highlight texture stretched over it, and each slot draws its
            // isometric block icon + number on top - same functionality as before, just with the
            // real frame art.
            const int hotbarSlots = 10;
            int hotbarScale = (int)UiLayout.FitScale(displaySize, new Vector2(169f, 16f));
            int slotSize = (int)UiLayout.Design(new Vector2(UiLayout.SlotSize), hotbarScale).X;
            int slotGap = (int)UiLayout.Design(new Vector2(UiLayout.SlotPitch - UiLayout.SlotSize), hotbarScale).X;
            int totalWidth = hotbarSlots * slotSize + (hotbarSlots - 1) * slotGap;
            int hotbarHeight = slotSize;
            float startX = UiLayout.Snap((displaySize.X - totalWidth) / 2f);
            float hotbarY = UiLayout.Snap(displaySize.Y - hotbarHeight - 16f);

            bool survival = _hud.Mode == GameMode.Survival;
            uint textColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));

            if (_hotbarImGuiId != IntPtr.Zero)
            {
                // Draw the whole slot frame as one stretched image.
                drawList.AddImage(
                    _hotbarImGuiId,
                    new Vector2(startX, hotbarY),
                    new Vector2(startX + totalWidth, hotbarY + hotbarHeight),
                    Vector2.Zero,
                    Vector2.One);
            }
            else
            {
                // Fallback if the embedded texture is missing: draw plain slot rects.
                uint slotBg = ImGui.ColorConvertFloat4ToU32(new Vector4(36 / 255f, 45 / 255f, 52 / 255f, 1f));
                uint slotBorder = ImGui.ColorConvertFloat4ToU32(new Vector4(100 / 255f, 150 / 255f, 200 / 255f, 1f));
                for (int i = 0; i < hotbarSlots; i++)
                {
                    float x = startX + i * (slotSize + slotGap);
                    drawList.AddRectFilled(new Vector2(x, hotbarY), new Vector2(x + slotSize, hotbarY + slotSize), slotBg);
                    drawList.AddRect(new Vector2(x, hotbarY), new Vector2(x + slotSize, hotbarY + slotSize), slotBorder);
                }
            }

            for (int i = 0; i < hotbarSlots; i++)
            {
                float x = startX + i * (slotSize + slotGap);
                var slotTopLeft = new Vector2(x, hotbarY);

                // Dim the transparent slot interior so block icons read clearly against the world
                // behind the hotbar (drawn first, under the icon and selection ring).
                uint slotDim = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.35f));
                drawList.AddRectFilled(slotTopLeft + new Vector2(3, 3), slotTopLeft + new Vector2(slotSize - 3, slotSize - 3), slotDim);

                if (i == _hud.SelectedSlot && _hotbarSelectImGuiId != IntPtr.Zero)
                {
                    // The 18x18 highlight box stretches over the whole slot (48px here). The selected
                    // slot gets a slightly larger box so the active choice pops out from the others.
                    const float selScale = 1.25f;
                    float selSize = UiLayout.Snap(slotSize * selScale);
                    var selCenter = slotTopLeft + new Vector2(slotSize * 0.5f, slotSize * 0.5f);
                    drawList.AddImage(
                        _hotbarSelectImGuiId,
                        selCenter - new Vector2(selSize * 0.5f, selSize * 0.5f),
                        selCenter + new Vector2(selSize * 0.5f, selSize * 0.5f),
                        Vector2.Zero,
                        Vector2.One);
                }

                // The frame texture's visible opening per slot is 12x12 at 1x (36x36 at 3x), so the
                // block icon is centered inside that opening. A 1px inset lets the block nearly fill
                // the slot while staying centered; the extra +1 on Y nudges it down a touch so the
                // cube sits optically centered in the frame.
                const int iconInset = 1;
                const int iconDrop = 2;
                bool isSelected = i == _hud.SelectedSlot;
                if (_hud.Hotbar != null && i < _hud.Hotbar.Count)
                {
                    int bid = _hud.Hotbar[i];
                    var hotUv = IconUv(bid, out IntPtr hotTex);
                    if (bid > 0 && hotTex != IntPtr.Zero)
                    {
                        // The selected item grows along with its highlight ring so the active slot
                        // reads as one bigger, emphasized cube.
                        float iconSize2 = UiLayout.Snap(isSelected ? slotSize * 1.16f : slotSize - iconInset * 2f);
                        float iconX = UiLayout.Snap(isSelected ? slotTopLeft.X + (slotSize - iconSize2) * 0.5f : slotTopLeft.X + iconInset);
                        float iconY = UiLayout.Snap(isSelected ? slotTopLeft.Y + (slotSize - iconSize2) * 0.5f + iconDrop : slotTopLeft.Y + iconInset + iconDrop);
                        drawList.AddImage(
                            hotTex,
                            new Vector2(iconX, iconY),
                            new Vector2(iconX + iconSize2, iconY + iconSize2),
                            new Vector2(hotUv.X, hotUv.Y),
                            new Vector2(hotUv.X + hotUv.Z, hotUv.Y + hotUv.W));
                    }
                    else
                    {
                        uint iconColor = bid > 0 ? ItemRegistry.MapColorOf(bid) : 0;
                        float iconSize2 = UiLayout.Snap(isSelected ? slotSize * 1.16f : slotSize - iconInset * 2f);
                        float iconX = UiLayout.Snap(isSelected ? slotTopLeft.X + (slotSize - iconSize2) * 0.5f : slotTopLeft.X + iconInset);
                        float iconY = UiLayout.Snap(isSelected ? slotTopLeft.Y + (slotSize - iconSize2) * 0.5f + iconDrop : slotTopLeft.Y + iconInset + iconDrop);
                        drawList.AddRectFilled(new Vector2(iconX, iconY), new Vector2(iconX + iconSize2, iconY + iconSize2), iconColor);
                    }
                }

                // Survival: show the per-slot hotbar count in the corner (stackable items only -
                // tools carry no count number, like Minecraft).
                if (survival && _hud.HotbarCounts != null)
                {
                    int bid = (_hud.Hotbar != null && i < _hud.Hotbar.Count) ? _hud.Hotbar[i] : 0;
                    int count = (i < _hud.HotbarCounts.Count) ? _hud.HotbarCounts[i] : 0;
                    if (bid > 0 && count > 0 && ItemRegistry.StackSizeOf(bid) > 1)
                    {
                        string countText = count.ToString();
                        var textSize = ImGui.CalcTextSize(countText);
                        drawList.AddText(UiLayout.Snap(
                            new Vector2(slotTopLeft.X + slotSize - textSize.X - 3f, slotTopLeft.Y + slotSize - textSize.Y - 2f)),
                            textColor, countText);
                    }
                }
                if (survival && _hud.Hotbar != null && i < _hud.Hotbar.Count
                    && _hud.HotbarDamage != null && i < _hud.HotbarDamage.Count)
                    DrawSlotDurabilityOverlay(drawList, slotTopLeft, slotTopLeft + new Vector2(slotSize),
                        _hud.Hotbar[i], _hud.HotbarDamage[i]);
            }

            // Encumbrance readout above the hotbar: how much ore is being carried and how
            // much that load is costing the player. Only shown once something is actually
            // weighing them down, so an empty inventory stays clean.
            if (_hud.WeightLevel > 0)
            {
                string weightLabel = $"WEIGHT {_hud.WeightLevel}/{GameWorld.MaxWeightLevel} ({_hud.CarriedWeightUnits})";
                uint weightColor = _hud.WeightLevel >= GameWorld.MaxWeightLevel
                    ? ImGui.ColorConvertFloat4ToU32(new Vector4(0.95f, 0.35f, 0.25f, 1f))
                    : ImGui.ColorConvertFloat4ToU32(new Vector4(0.95f, 0.78f, 0.35f, 1f));
                drawList.AddText(new Vector2(startX, hotbarY - 20f), weightColor, weightLabel);
            }

            // Healthbar: one heart centered directly above the hotbar. Health 10..1 maps to the ten
            // filled hearts in reading order (top row left->right skipping the blank cell, then
            // middle row left->right); health 0 (death) is the dark r1c5 heart. Each point of
            // damage removes one slice - the sprite gets progressively darker/emptier. Survival
            // only: invulnerable creative players don't need a healthbar.
            if (_healthbarImGuiId != IntPtr.Zero && survival)
            {
                float heartScale = hotbarScale;
                float heartSize = HealthbarSpriteSize * heartScale;
                // Snap to whole pixels so the linear sampler doesn't bleed between texels.
                float heartX = (float)Math.Floor((displaySize.X - heartSize) / 2f);
                float heartY = (float)Math.Floor(hotbarY - heartSize - 10f);

                // Heartbeat: when health is halfway depleted or worse (<=5) the heart bobs in the
                // classic "lub-dub" rhythm: bump, pause, bump bump, pause, bump, pause, bump bump.
                int hp = Math.Clamp(_hud.PlayerHealth, 0, 10);
                if (hp <= 5)
                {
                    double t = ImGui.GetTime();
                    double tInCycle = t % HealthbeatCycle;
                    double bob = 0;
                    for (int i = 0; i < HealthbeatTimes.Length; i++)
                    {
                        double u = tInCycle - HealthbeatTimes[i];
                        if (u >= 0 && u < HealthbeatBumpDur)
                        {
                            bob += HealthbeatAmps[i] * Math.Sin(Math.PI * u / HealthbeatBumpDur);
                        }
                    }
                    heartY = UiLayout.Snap(heartY + (float)bob);
                }

                // Sprite order (reading order, skipping the blank r0c5 cell):
                //   health 10..6 -> row 0, cols 0..4
                //   health 5..0  -> row 1, cols 0..5
                int spriteRow, spriteCol;
                if (hp >= 6)
                {
                    spriteRow = 0;
                    spriteCol = 10 - hp; // hp10->c0, hp9->c1, ... hp6->c4
                }
                else
                {
                    spriteRow = 1;
                    spriteCol = 5 - hp;  // hp5->c0, hp4->c1, ... hp0->c5 (death)
                }

                float u0 = (spriteCol * HealthbarGridPitch + 1f) / 90f;
                float v0 = (spriteRow * HealthbarGridPitch + 1f) / 45f;
                var uv0 = new Vector2(u0, v0);
                var uv1 = new Vector2(u0 + HealthbarSpriteSize / 90f, v0 + HealthbarSpriteSize / 45f);
                var heartPos0 = new Vector2(heartX, heartY);
                var heartPos1 = new Vector2(heartX + heartSize, heartY + heartSize);
                drawList.AddImage(
                    _healthbarImGuiId,
                    heartPos0,
                    heartPos1,
                    uv0,
                    uv1);

                // On any health change the near-black outline flashes white for a brief beat.
                if (_healthFlashTimer > 0f && _healthbarFlashImGuiId != IntPtr.Zero)
                {
                    drawList.AddImage(
                        _healthbarFlashImGuiId,
                        heartPos0,
                        heartPos1,
                        uv0,
                        uv1);
                }
            }

            // Ore-cart cargo container.
            if (_hud.OreCartOpen)
            {
                DrawOreCartWindow(displaySize);
            }

            // Legacy Survival keeps its inventory 2x2. Frontier Survival requires a physical
            // rough workbench for that grid, so E stays a bag/inventory screen there.
            if (_hud.Mode == GameMode.Survival && _hud.InventoryOpen && !_hud.FrontierProgression)
            {
                DrawCraftingWindow(displaySize);
            }
            else if (_hud.InventoryOpen)
            {
                DrawInventoryWindow(displaySize);
            }

            // Workbench crafting menu (right-click a workbench block) - also shown in Complex mode via E in Classic mode above.
            if (_hud.CraftingOpen)
            {
                DrawCraftingWindow(displaySize);
            }

            // Kiln / furnace screen (right-click a kiln or forge).
            if (_hud.SmeltOpen)
            {
                DrawSmeltWindow(displaySize);
            }

            // Biome teleport menu (B key).
            if (_hud.BiomeMenuOpen)
            {
                DrawBiomeMenu(displaySize);
            }

            if (_hud.ChatOpen)
            {
                DrawChatCommandWindow(displaySize);
            }

            // Selected block label (removed from the HUD).

            // Construction progress is normal-play HUD feedback, not a debug-only diagnostic.
            if (!string.IsNullOrWhiteSpace(_hud.SteveBuilderStatus))
            {
                var statusSize = ImGui.CalcTextSize(_hud.SteveBuilderStatus);
                var statusPos = new Vector2(Math.Max(12f, displaySize.X - statusSize.X - 18f), 12f);
                uint statusBg = ImGui.ColorConvertFloat4ToU32(new Vector4(0.02f, 0.10f, 0.15f, 0.72f));
                uint statusColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0.62f, 0.91f, 1.0f, 1f));
                drawList.AddRectFilled(statusPos - new Vector2(6, 3), statusPos + statusSize + new Vector2(6, 3), statusBg);
                drawList.AddText(statusPos, statusColor, _hud.SteveBuilderStatus);
            }

            if (_hud.FastForwardActive)
            {
                const string fastForwardLabel = "6× FAST FORWARD";
                var fastForwardSize = ImGui.CalcTextSize(fastForwardLabel);
                float fastForwardY = string.IsNullOrWhiteSpace(_hud.SteveBuilderStatus) ? 12f : 36f;
                var fastForwardPos = new Vector2(Math.Max(12f, displaySize.X - fastForwardSize.X - 18f), fastForwardY);
                uint fastForwardBg = ImGui.ColorConvertFloat4ToU32(new Vector4(0.12f, 0.08f, 0.01f, 0.76f));
                uint fastForwardColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.78f, 0.32f, 1f));
                drawList.AddRectFilled(fastForwardPos - new Vector2(6, 3), fastForwardPos + fastForwardSize + new Vector2(6, 3), fastForwardBg);
                drawList.AddText(fastForwardPos, fastForwardColor, fastForwardLabel);
            }

            // "World saved" toast (appears after manual saves and background autosaves).
            if (_hud.SaveToast > 0f)
            {
                const string toast = "World saved";
                var toastPos = new Vector2(12, 40);
                var toastSize = ImGui.CalcTextSize(toast);
                uint toastBg = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.47f));
                drawList.AddRectFilled(toastPos - new Vector2(6, 3), toastPos + toastSize + new Vector2(6, 3), toastBg);
                drawList.AddText(toastPos, textColor, toast);
            }

            if (_hud.StatusToastTimer > 0f && !string.IsNullOrWhiteSpace(_hud.StatusToast))
            {
                var statusPos = new Vector2(12, 64);
                var statusSize = ImGui.CalcTextSize(_hud.StatusToast);
                uint statusBg = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.6f));
                uint statusColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.82f, 0.48f, 1f));
                drawList.AddRectFilled(statusPos - new Vector2(6, 3), statusPos + statusSize + new Vector2(6, 3), statusBg);
                drawList.AddText(statusPos, statusColor, _hud.StatusToast);
            }

            // Older-generation warning (world was made before terrain versioning, or with an
            // older generation - unexplored terrain may regenerate differently).
            if (_hud.GenWarning > 0f)
            {
                const string warning = "Older terrain generation: unexplored areas may look different";
                var warnPos = new Vector2(12, _hud.StatusToastTimer > 0f ? 88 : 64);
                var warnSize = ImGui.CalcTextSize(warning);
                uint warnBg = ImGui.ColorConvertFloat4ToU32(new Vector4(0.35f, 0.2f, 0f, 0.6f));
                uint warnColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.85f, 0.3f, 1f));
                drawList.AddRectFilled(warnPos - new Vector2(6, 3), warnPos + warnSize + new Vector2(6, 3), warnBg);
                drawList.AddText(warnPos, warnColor, warning);
            }

            // Hand Editor (F8): tune the first-person hand/held-block pose live, then copy the
            // values line back to the dev. Frees the mouse (Program disables mouse look while
            // open) so the sliders are draggable.
            if (_hud.HandEditorOpen)
            {
                ImGui.SetNextWindowPos(new Vector2(8, 320), ImGuiCond.FirstUseEver);
                ImGui.SetNextWindowSize(new Vector2(440, 0), ImGuiCond.FirstUseEver);
                ImGui.Begin("Hand Editor", ImGuiWindowFlags.NoCollapse);
                
                // ---- Hand (arm pose) ----
                ImGui.Text("Hand (arm pose)");
                ImGui.SliderFloat("handScale", ref _handScale, 0.4f, 1.4f);
                ImGui.SliderFloat("sx (right)", ref _handSx, 0.2f, 0.9f);
                ImGui.SliderFloat("sy (down)", ref _handSy, -1.2f, -0.3f);
                ImGui.SliderFloat("sz (forward)", ref _handSz, -1.0f, -0.2f);
                ImGui.SliderFloat("basePitch", ref _handBasePitch, -1.4f, 0.2f);
                ImGui.SliderFloat("baseYaw", ref _handBaseYaw, -0.9f, 0.9f);
                ImGui.Separator();
                
                // ---- Held item / block (in the fist) ----
                ImGui.Text("Held item / block (in the fist)");
                ImGui.SliderFloat("heldX (left/right)", ref _heldOffsetX, -0.8f, 0.8f);
                ImGui.SliderFloat("heldY (up/down)", ref _heldOffsetY, -0.8f, 0.8f);
                ImGui.SliderFloat("heldZ (forward/back)", ref _heldOffsetZ, -1.0f, 0.5f);
                ImGui.SliderFloat("heldBlockScale", ref _heldBlockScale, 0.2f, 4f);
                ImGui.SliderFloat("heldItemScale", ref _heldItemScale, 0.02f, 1.2f);
                ImGui.SliderFloat("heldThickness (sprite px)", ref _heldThickness, 0f, 4f);
                ImGui.Separator();
                
                // Angle controls - wider ranges so you can clip the item INTO the hand
                ImGui.Text("Global angles (applied after item's own display transform)");
                ImGui.SliderFloat("heldYaw (turn)", ref _heldYaw, -3.14f, 3.14f);      // full circle
                ImGui.SliderFloat("heldPitch (tilt)", ref _heldPitch, -3.14f, 3.14f);   // full circle
                ImGui.SliderFloat("heldRoll (twist)", ref _heldRoll, -3.14f, 3.14f);    // full circle
                ImGui.Separator();
                
                // Per-item display transform override (shown for the currently held item)
                var hotbar = _hud.Hotbar;
                if (hotbar != null && hotbar.Count > 0)
                {
                    int sel = _hud.SelectedSlot;
                    if (sel >= 0 && sel < hotbar.Count)
                    {
                        int id = hotbar[sel];
                        if (id > 0)
                        {
                            var dRot = ItemRegistry.HeldRotationOf(id);
                            var dTrans = ItemRegistry.HeldTranslationOf(id);
                            float dScale = ItemRegistry.HeldScaleOf(id);
                            
                            bool hasRot = dRot != (0, 0, 0);
                            bool hasTrans = dTrans != (0, 0, 0);
                            bool hasScale = dScale != 1f;
                            
                            if (hasRot || hasTrans || hasScale)
                            {
                                ImGui.Text($"Per-item display ({ItemRegistry.GetName(id)}):");
                                ImGui.Text($"  rotation:    {dRot.x:0.#}, {dRot.y:0.#}, {dRot.z:0.#} deg");
                                ImGui.Text($"  translation: {dTrans.x:0.###}, {dTrans.y:0.###}, {dTrans.z:0.###}");
                                ImGui.Text($"  scale:       {dScale:0.###}");
                                ImGui.Separator();
                            }
                        }
                    }
                }
                
                // Copy lines
                string copyLine = string.Format(
                    "handScale={0:0.###}f, sx={1:0.###}f, sy={2:0.###}f, sz={3:0.###}f, basePitch={4:0.###}f, baseYaw={5:0.###}f",
                    _handScale, _handSx, _handSy, _handSz, _handBasePitch, _handBaseYaw);
                string heldCopyLine = string.Format(
                    "heldX={0:0.###}f, heldY={1:0.###}f, heldZ={2:0.###}f, heldBlockScale={3:0.###}f, heldItemScale={4:0.###}f, heldThickness={5:0.###}f, heldYaw={6:0.###}f, heldPitch={7:0.###}f, heldRoll={8:0.###}f",
                    _heldOffsetX, _heldOffsetY, _heldOffsetZ, _heldBlockScale, _heldItemScale, _heldThickness, _heldYaw, _heldPitch, _heldRoll);
                ImGui.Text("Copy hand:");
                ImGui.TextWrapped(copyLine);
                ImGui.Text("Copy held:");
                ImGui.TextWrapped(heldCopyLine);
                ImGui.TextColored(new Vector4(0.6f, 1f, 0.6f, 1f), "Tip: negative heldZ pushes item INTO the hand");
                ImGui.End();
            }

            // Debug overlay (F3)
            if (_hud.ShowDebug)
            {
                uint debugColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 0f, 1f));
                var debugLines = new List<string>(48);
                void Line(string text)
                {
                    debugLines.Add(text);
                }

                Line($"FPS: {_hud.Fps:0.0}");
                if (_cameraPosition.HasValue)
                    Line($"FogCam: {_cameraPosition.Value.X:0.0}, {_cameraPosition.Value.Y:0.0}, {_cameraPosition.Value.Z:0.0}  range: {_fogParams[4]:0.0}-{_fogParams[5]:0.0}");
                string fogEligibility = _fogDebugEligible ? "eligible" : "not eligible";
                string fogRoll = !_fogDebugEligible ? "n/a" : _fogDebugFoggy ? "foggy" : "clear";
                string fogPreset = !_fogDebugFoggy ? "normal" : _fogDebugTargetEnd <= 32f ? "Tiny" : "Short";
                Line($"Fog cycle: day {_fogDebugScheduleDay} ({fogEligibility}), 1/5: {fogRoll}");
                Line($"Fog fade-in counter: {_fogDebugBlend:P0} day | active: {_fogDebugEffectBlend:P0}");
                Line($"Fog range: {_fogDebugEffectiveEnd:0}/{_fogEnd:0} blocks | {fogPreset}");
                Line(_cloudWeatherDayIndex == long.MinValue
                    ? "Clouds: pending"
                    : $"Clouds: {_cloudWeatherProfile} | weather day {_cloudWeatherDayIndex + 1}");
                Line($"Particles: {_particleCount} | Seed: {_hud.WorldSeed} | Gen: {_hud.WorldGenSaved}/{_hud.WorldGenCurrent}");
                Line($"Flight collision: {(_hud.CreativeFlightMode ? "ON" : "OFF")} | Noclip [F2]: {(_hud.NoclipMode ? "ON" : "OFF")} | Fullbright [F6]: {(_hud.Fullbright ? "ON" : "OFF")}");
                if (!string.IsNullOrEmpty(_hud.NetStatus)) Line($"Net: {_hud.NetStatus}");
                if (!string.IsNullOrEmpty(_hud.BiomeText)) Line($"Biome: {_hud.BiomeText}");
                Line($"XYZ: {_hud.PlayerX:0.000} / {_hud.PlayerY:0.000} / {_hud.PlayerZ:0.000}");
                Line($"Block: {(int)Math.Floor(_hud.PlayerX)} / {(int)Math.Floor(_hud.PlayerY)} / {(int)Math.Floor(_hud.PlayerZ)} | Chunk: L{Cubuild.ChunkManager.LayerForWorldY((int)Math.Floor(_hud.PlayerY))} {_hud.PlayerChunkX},{_hud.PlayerChunkZ}");
                Line($"Update {_hud.UpdateMs:0.0} | Mesh {_hud.MeshMs:0.0} | Upload {_hud.UploadMs:0.0} | Render {_hud.RenderMs:0.0} ms | Entity {_hud.EntityMs:0.0} ms ({_hud.EntityCount})");
                if (!string.IsNullOrEmpty(_hud.MobDiagnostics)) Line(_hud.MobDiagnostics);
                Line($"Facing: {_hud.FacingText}");
                if (!string.IsNullOrEmpty(_hud.SaplingGrowthText)) Line(_hud.SaplingGrowthText);
                if (_hud.SteveAIDiagnostics != null)
                {
                    foreach (string steveDiagnostic in _hud.SteveAIDiagnostics)
                        Line(steveDiagnostic);
                }
                if (!string.IsNullOrEmpty(_hud.RenderDistanceText))
                {
                    Line(_hud.RenderDistanceText);
                }

                var diagnostics = _hud.ChunkDiagnostics;
                if (diagnostics != null)
                {
                    long worldTicks = Math.Max(0L, _hud.WorldTime);
                    Line($"World: {_hud.WorldName} | Day {worldTicks / 24000 + 1}, tick {worldTicks % 24000}");
                    Line($"Render radius: {diagnostics.RenderRadius} | Cull: {diagnostics.CullMode} -> {(diagnostics.GpuCullActive ? "GPU active" : "CPU active")} (GPU supported: {(diagnostics.GpuCullSupported ? "yes" : "no")}) [F7]");
                    Line($"HZB: {diagnostics.HzbStatus}");
                    Line($"Chunks: loaded {diagnostics.LoadedChunks} | dirty mesh {diagnostics.DirtyMeshQueueCount} | uploaded ranges {diagnostics.UploadedChunkRanges} | draws {diagnostics.DrawCommandCount}");
                    Line($"Uploads: pending {diagnostics.PendingUploads} | last frame stream {diagnostics.LastFrameStreamUploads}, priority {diagnostics.LastFramePriorityUploads}");
                    Line($"Mega buffers (tail/cap): VB {diagnostics.VertexBufferTailBytes / (1024.0 * 1024.0):0.0}/{diagnostics.VertexBufferCapacityBytes / (1024.0 * 1024.0):0.0} MiB, IB {diagnostics.IndexBufferTailBytes / (1024.0 * 1024.0):0.0}/{diagnostics.IndexBufferCapacityBytes / (1024.0 * 1024.0):0.0} MiB | pending copies {diagnostics.PendingBufferCopies}");
                    Line($"Nearby chunks L{Cubuild.ChunkManager.LayerForWorldY((int)Math.Floor(_hud.PlayerY))} (x -4..+4; z rows +4..-4; @ player, X target):");
                    Line("U drawable, d dirty, m queued/meshing, M awaiting upload, 0 empty, . unloaded");
                    foreach (string mapRow in diagnostics.NearbyMapRows) Line(mapRow);
                    foreach (string targetLine in diagnostics.TargetLines) Line(targetLine);
                }

                // A translucent backing keeps the expanded diagnostic readout legible over both
                // bright sky and dark caves without turning it into an interactive window.
                float maxWidth = 0f;
                foreach (string line in debugLines)
                    maxWidth = Math.Max(maxWidth, ImGui.CalcTextSize(line).X);
                const float debugLineHeight = 16f;
                var panelMin = new Vector2(4f, 4f);
                var panelMax = new Vector2(12f + maxWidth, 8f + debugLines.Count * debugLineHeight);
                uint panelColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0.58f));
                drawList.AddRectFilled(panelMin, panelMax, panelColor, 3f);
                for (int i = 0; i < debugLines.Count; i++)
                    drawList.AddText(new Vector2(8f, 6f + i * debugLineHeight), debugColor, debugLines[i]);

                // Nametags: project each mob's position above its head into screen space and draw
                // its type label, so invisible/broken mobs are still verifiable in the F3 overlay.
                if (_viewProjection.HasValue && _cameraPosition.HasValue)
                {
                    uint tagColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 1f));
                    for (int i = 0; i < _allMobRenderData.Count; i++)
                    {
                        var md = _allMobRenderData[i];
                        var screen = WorldToScreen(new Cubuild.Point3D(md.Position.X, md.Position.Y + 1.8, md.Position.Z));
                        if (screen.HasValue)
                        {
                            drawList.AddText(screen.Value - new Vector2(0, 14), tagColor, md.MobType);
                        }
                    }
                }
            }
            PopUiTheme();
        }

        // Projects a world-space point to screen pixel coordinates using the current
        // view-projection matrix (the renderer owns both the camera and the HUD pass). Returns
        // null when the point is behind the camera.
        private System.Numerics.Vector2? WorldToScreen(Cubuild.Point3D world)
        {
            if (!_viewProjection.HasValue) return null;
            var vp = _viewProjection.Value;
            var relative = new System.Numerics.Vector3(
                (float)(world.X - _renderOriginX),
                (float)(world.Y - _renderOriginY),
                (float)(world.Z - _renderOriginZ));
            var clip = System.Numerics.Vector4.Transform(new System.Numerics.Vector4(relative, 1f), vp);
            if (clip.W <= 0f) return null;
            var ndc = new System.Numerics.Vector2(clip.X / clip.W, clip.Y / clip.W);
            var io = ImGui.GetIO();
            float x = (ndc.X * 0.5f + 0.5f) * io.DisplaySize.X;
            float y = (1f - ndc.Y * 0.5f - 0.5f) * io.DisplaySize.Y;
            return new System.Numerics.Vector2(x, y);
        }

    }
}
