# Cubuild Playtest Build

Alternate Timeline is a separate experimental branch and profile. Build/run its own **Cubuild.exe**; do not copy the executable over the normal install. The title bar identifies this branch. Its worlds and custom content live separately from normal Cubuild.

Windows SmartScreen may warn that the app is unsigned; choose “More info” → “Run anyway” if you trust the sender.

## What to test

1. Start both a Creative world and a Survival world; test the survival tool/ore/station loop.
2. In Survival, punch a tree, craft planks and sticks in the 2x2 hand grid, then make a wood
   pickaxe/axe/shovel and a carpenter's workbench. Flint and sap are optional early upgrades,
   not prerequisites for your first tools.
3. Progress through the tool/ore ladder, kiln, forge, and mason's bench; check that under-tier
   picks do not harvest advanced ore.
4. Try rail freight, boats, bombs and spikes. Park an ore cart within 4.5 blocks of a forge and test
   **Load Cart** / **Store Output**; save/load with a linked train.
5. Open **Custom Blocks** from the title screen, create/place one, save, quit, and reload it.
6. Optional: send a `.cubuild` save to another install and confirm its embedded custom blocks load.

## Controls

- **W / A / S / D** — move.
- **Mouse** — look; **left click** mine/attack; **right click** place/use/interact.
- **Mouse wheel** — change hotbar slot.
- **1–9, 0** — select hotbar slots 1–10.
- **Space** — jump / swim up / ascend in creative flight.
- **Double-tap Space** — toggle creative flight.
- **Left Shift** — descend while flying / swim down.
- **Left or Right Ctrl** — faster creative flight (no ground sprint).
- **E** — inventory; **Q** — drop one item.
- **Esc** — close a menu, pause, or resume.
- **F5** — third-person view; **F11** — fullscreen.
- **F** — cycle render distance; **T** — advance time.

These bindings are intentionally disabled in this build: **F2, Enter, F3, F6, F7, F8, B, G, H, P, J, O, L, and /**.
Chat and chat commands are unavailable. Multiplayer is disabled. Survival is unlocked but still
in active development; tool durability now works, while hunger and mob drops remain unfinished.

## Custom blocks

- Only the display name is entered; the internal identity is generated automatically.
- The six face textures are edited separately; the cube preview can be rotated with the middle mouse button.
- Click a block's icon in the Custom Blocks list to edit it.
- Blocks are limited to 126 custom entries.
- Duplicate display names are allowed; use the icon preview to tell them apart.
- Custom blocks are cube-shaped only in this build.

## Where data is stored

- World saves: `%LOCALAPPDATA%\Cubuild-AlternateTimeline\saves`.
  To test an existing world, copy its `.cubuild` file into this folder; this does not alter the normal-profile copy.
- Custom block definitions and textures: `%LOCALAPPDATA%\Cubuild-AlternateTimeline\CustomContent\custom_blocks.json`.
- Runtime logs: `%LOCALAPPDATA%\Cubuild-AlternateTimeline\logs`.
- Native fallback libraries: `%LOCALAPPDATA%\Cubuild-AlternateTimeline\native`.

World saves use the v29 format. Older saves are upgraded when saved by this build. Loading a world
automatically imports any custom blocks embedded in that save that are not installed yet. Share a
world by sending its `.cubuild` file; the custom block definitions travel inside it.

To share your custom block pack separately, copy `custom_blocks.json` from the path above. Keep the file intact; it contains the permanent IDs and texture data.

## Reporting bugs

Please include:

- What you did and what you expected.
- The exact error or a screenshot.
- The relevant save file if the problem is world-specific.
- `app_error.log` / `save_error.log` if present.

## Known limitations

- Multiplayer is unavailable; Survival is playable but unfinished.
- Hunger and mob loot are not implemented yet; food still restores health only.
- Ceramic, darkstone, rubber and the cloth/color palette blocks remain Creative-only for now.
- Each kiln/forge keeps its own input, fuel, output, and processing state; processing continues while its chunk is loaded.
- The Howler uses a temporary zombie appearance and has no dedicated scream audio yet.
- Howler spawn targeting/cooldowns are being tuned; report unexpectedly frequent spawns.
- The bluestone/shimmerrock charge loop is experimental and still needs hands-on balance testing.
- Falling blocks now persist in flight through saves; verify with a sand/gravel fall near a chunk edge.
- Chat and commands are unavailable.
- Custom blocks cannot be deleted or reordered yet.
- Custom blocks are full cubes with six textures; no slabs, stairs, fluids, or custom shapes.
- Networking does not yet translate custom block packs between clients.
