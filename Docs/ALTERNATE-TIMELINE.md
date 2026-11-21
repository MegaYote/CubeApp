# Cubuild: Alternate-Timeline Design

_Working vision for the isolated `experimental/alternate-timeline` branch._

## The promise

**Make a world that remembers what you do in it.** Explore a strange, stitched-together
voxel world; establish a place worth returning to; build systems that change how the
world behaves; and watch the land and its inhabitants respond to your presence.

This is not a Minecraft remake checklist. Cubuild's identity is a **living frontier
sandbox**: broad freedom, tactile building, odd terrain, logistics, and autonomous
people, tied together by persistent world state. The player can ignore any one strand
and still play their own way.

## Pillars

1. **The world keeps receipts.** Time spent, places worked, stations built, ground items,
   scheduled ecology, and important locations persist. These facts are initially quiet;
   later systems may consult them to create consequences and opportunities.
2. **Materials have verbs, not just tiers.** A material should suggest a kind of action
   or system it enables. Bluestone's battery/charge identity is a promising example, but
   is explicitly parked until revived.
3. **Infrastructure creates freedom.** Carts, rails, boats, workstations, storage and
   future automation should remove friction and open routes, not just be decorative
   recipes.
4. **People are part of the simulation.** Steve survivors should have homes, projects,
   needs, memory and relationships to places. They are not a wave-spawn reward or a
   scripted quest marker.
5. **Pressure is legible and optional.** Risk should emerge from where the player goes
   and what they build. Preparation and engineering should offer counters; avoid fixed
   escalating wave schedules as the default survival loop.
6. **Discovery beats checklisting.** Biomes, terrain eras, landmarks and systems should
   reward curiosity. Guidance can exist as an in-world journal, but should not turn the
   game into a mandatory quest chain.

## The intended play rhythm

**Wander → notice → settle → connect → transform → wander farther.**

The player finds an unusual place or useful resource; makes a provisional camp; turns
raw finds into a small capability; builds a route or station that changes what is
possible; and follows that new capability toward the next discovery. A settled area
gradually becomes *theirs* through accumulated presence and construction, not a menu
claim or a sudden scripted event.

## Design constraints

- Preserve the existing blocks, items, world, renderer, saves, and creative sandbox.
- Prefer making existing systems cooperate over adding parallel subsystems.
- Keep internal world-memory layers invisible until they support an intentionally
  designed player-facing consequence.
- Persist anything whose loss on reload would feel like the world forgot something
  important. Rebuild derived state from authoritative chunk data when practical.
- Keep features data-driven where the game already uses JSON catalogs.
- Make experimental changes only on this branch/worktree. `main` is the safe return point.
- Do not implement the parked Howler concept or bluestone battery without deliberately
  revisiting those ideas.
- Hunger remains deferred; food currently restores health only.

## Current branch focus

The branch is intentionally free to evolve beyond one vertical slice. The first effort
is to deepen and connect existing foundations—persistent territory, chunk attention,
points of interest, block ticks, settlers, transport, and survival progression—then
use playtests to decide which new world behavior earns its complexity. The roadmap is
living; a feature is not accepted just because it sounds ambitious.

## Parking lot

- Bluestone as a charge-storing crystal / battery, with shimmerrock as a lamp or charge
  indicator. See `Docs/PARKED-IDEAS.md`.
- The Howler alarm/support enemy concept. It is parked and not part of this first pass.
- Hunger textures and hunger mechanics. User wants to defer implementation.
