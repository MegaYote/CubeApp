# Alternate Timeline QA Checklist

Run against the branch build only. Save data must resolve to
`%LOCALAPPDATA%\Cubuild-AlternateTimeline`; never overwrite the normal
`%LOCALAPPDATA%\Cubuild` profile during testing.

## Current foundations

- [ ] `--profile-selftest` reports the alternate profile path.
- [ ] `--save-selftest` round-trips v29 player/world-memory, vehicle, tool, station, and falling-block fields.
- [ ] Load a v24 normal-branch save from a copied file; normal source remains unchanged.
- [ ] Save/reload a linked locomotive + cart + ore cart; links, speed, velocity and cargo persist.
- [ ] Territory time/centre, attention heat, POIs, pending scheduler ticks and ground drops survive reload.

## Survival opening

- [ ] Fresh Survival start: punch a tree, craft logs to planks and planks to sticks in the 2x2 grid.
- [ ] Craft the wood pickaxe/axe/shovel and carpenter's workbench by hand without needing a rare flint or sap drop.
- [ ] Mine cobblestone, craft a stone pickaxe at the carpenter's bench, then build the kiln/forge chain.
- [ ] Confirm flint/sap are useful optional sidegrades rather than blockers to basic progress.
- [ ] Reach raw iron/copper, smelt it at the forge, and craft the next tool tier.

## Bluestone / shimmerrock

- [ ] Right-click dark shimmerrock with bluestone: consumes exactly one crystal, sets charge 15/15, emits light.
- [ ] Full or invalid target refuses without consuming bluestone.
- [ ] Charged shimmerrock decays one level per 90 seconds of simulation, then goes dark.
- [ ] Save/reload before decay; charge and scheduled decay remain correct.
- [ ] Charge/decay on chunk borders relights neighboring chunks correctly.

## Howler

- [ ] Does not spawn in Creative; naturally spawns only when a local attention hotspot exists.
- [ ] Uses ground navigation only; no flight/hover; never receives ordinary player-chase behavior.
- [ ] Wind-up is visible through render data; a hit interrupts and applies retry delay.
- [ ] Completed scream respects pack throttle, darkness, loaded-chunk checks and zombie caps.
- [ ] No assets/audio are assumed; placeholder model can be replaced without changing behavior.

## Survival durability and world persistence

- [ ] Tool damage follows the item through hotbar, bag, cursor, crafting, quick-move and save/load.
- [ ] Tool breaks cleanly at maximum damage; creative mode never wears tools.
- [ ] Each placed kiln/forge retains independent input, fuel, output and progress after closing/reloading.
- [ ] Active station processing pauses only when its world chunk is unloaded.
- [ ] Falling sand/gravel saved in flight resumes and lands exactly once after reload, including when its destination chunk is temporarily unavailable.

## Logistics / polish (manual regression pending)

- [ ] Park an uncoupled ore cart beside a forge: **Load Cart** moves valid raw ore into input; **Store Output** moves ingots/products back without losing or duplicating stacks.
- [ ] A long rail route and linked train survive an autosave and manual save/load round trip.
- [ ] Open every container at multiple window sizes / display scales; click hitboxes match the visible grid.
- [ ] Recheck title screen, Creative sandbox, Survival start, old saves and custom-block palette.

## GUI and interaction regression (manual)

- [ ] From the title, use Singleplayer → Create World → Back → World Select → Back; Escape returns one level at a time, including dismissing Rename first.
- [ ] Open Settings from both title and pause; Back/Escape returns to the correct screen and pause settings keep the frozen world visible behind the panel.
- [ ] Open the custom-block list/editor; Escape/Cancel returns cleanly, and pencil/erase/fill/eyedropper, face selection, undo and redo still target the visible pixel grid.
- [ ] At 100%, 75% and 50% window sizes, check that the hotbar and each inventory/container panel stays on-screen, pixel-aligned and clickable at the visible cells.
- [ ] In Survival, right-click a single-item bag stack and a worn tool: each picks up exactly one item and the tool's durability remains unchanged; right-click placement deposits one.
- [ ] Right-click a multi-item bag or crafting-grid stack (rounded-up half), left-click the remainder into another slot, and verify no item is lost or duplicated.
- [ ] Shift-left-click bag↔hotbar stacks with partial matching stacks and empty destinations; verify the cursor stays unchanged and selected-hotbar contents update immediately.
- [ ] In the workbench, transfer ingredients from both bag and hotbar, collect a result with left/right click, and confirm tool rejection / no-recipe / full-cursor feedback is visible.
- [ ] In a kiln and forge, test input/fuel/output with left/right click, incompatible items, a worn tool, full output cursor and both freight buttons; refused actions explain why and consume nothing.
- [ ] In ore-cart cargo, transfer a multi-item stack both ways and right-click a single cargo item; close with E/Escape while holding an item and verify it returns to inventory.
- [ ] In every open panel, close with E/Escape while holding a cursor stack and verify it is returned or dropped as overflow; click outside intentionally and verify left throws all, right throws one.
- [ ] While a menu is open, type into text fields, use the mouse wheel, click the world behind the panel, then close it; text/focus stays in the field and gameplay/mouse capture does not leak through.
- [ ] Click each title/world/create/settings/pause/death action once; verify one transition/action only and no stale click activates after a screen change.

Record any failure with the exact steps, save copy, screenshot, and `Cubuild-crash.log`.
