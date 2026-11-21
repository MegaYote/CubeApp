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

Record any failure with the exact steps, save copy, screenshot, and `Cubuild-crash.log`.
