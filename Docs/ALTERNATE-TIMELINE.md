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
   or system it enables. Bluestone becomes a stored-energy crystal that can connect
   stations, shimmerrock and infrastructure.
3. **Infrastructure creates freedom.** Carts, rails, boats, workstations, storage and
   automation should remove friction and open routes, not just be decorative recipes.
4. **Factories are player-designed systems.** Machines have understandable inputs,
   outputs, rates, capacities and power needs. Players decide how materials move between
   them; the game should reward a clever layout, not hide production behind one magic
   crafting block. Manual operation stays viable, while automation is an open-ended
   engineering path.
5. **People are part of the simulation.** Steve survivors should have homes, projects,
   needs, memory and relationships to places. They are not a wave-spawn reward or a
   scripted quest marker.
6. **Pressure is legible and optional.** Risk should emerge from where the player goes
   and what they build. Preparation and engineering should offer counters; avoid fixed
   escalating wave schedules as the default survival loop.
7. **Discovery beats checklisting.** Biomes, terrain eras, landmarks and systems should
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
- Howler and bluestone charge are active experiments in this branch. Keep their first
  versions legible, bounded, and compatible with ordinary sandbox play.
- Hunger remains deferred; food currently restores health only.

## Alternate-timeline arc

This branch is not capped at one vertical slice. The work should progressively make
multiple existing systems serve the same fantasy, while keeping each milestone playable.

### 1. Make the world reliably remember

- Persist logically persistent state: train couplings and momentum, per-station contents
  and work-in-progress, pending ecology ticks, in-flight falling blocks, ground items,
  territory, attention, POIs, and per-tool wear.
- Rebuild derived caches from authoritative chunk/entity state after load.
- Keep old saves readable and verify save/load round trips.
- Bring player-facing playtest instructions into line with actual Survival availability.

### 2. Give infrastructure a reason to exist

- Make the ore cart a real logistics tool: load resources, haul them to a station, unload
  them into processing without manually walking every stack.
- Preserve linked locomotives/carts through save/load so a rail line is infrastructure,
  not a temporary ride.
- Make kiln/forge processing compatible with transport and station workflows.
- Turn the current cart-transfer controls into the first closed factory loop, then add
  optional automatic loading/processing/output for a parked cart at a station.
- Give machines readable rates, capacities, input/output compatibility, and safe failure
  behavior (blocked output stalls without consuming resources).
- Keep the existing manual crafting path available; automation is optional leverage.
- Add a bluestone charge loop with shimmerrock as the first practical consumer; choose
  the storage form to fit existing metadata, lighting, and save systems.
- Make tool durability a meaningful, persisted resource cost rather than leaving the
  current inventory durability stub inert.

### 3. Let settlements become part of the world

- Use internal territory, attention, POI and Steve refuge/project memory to recognize
  where the player and settlers have actually established themselves.
- Let existing hostile ecology respond gradually and legibly to activity, without fixed
  escalating wave schedules; add the ground-bound Howler as a rare alarm/support threat.
- Make settlers recognize useful places and contribute with existing build/craft/gather
  behaviors before inventing a parallel NPC quest system.

### 4. Finish the physical world

- Falling sand/gravel should remain in the save while airborne, then settle into the
  authoritative chunk grid on landing.
- Keep scheduled fluid, growth, decay and torch events bounded and coherent across unloads.
- Repair explicit TODOs or player-facing controls that silently fail rather than leaving
  placeholder behavior in the alternate build.

### 5. Expand outward and downward

- Give deep and sky layers discoveries that improve the frontier, not just new scenery.
- Make rare landmarks and terrain eras rewarding to reach and useful to revisit.
- Use rare landmarks and terrain eras to reward deeper investment in the frontier.

The roadmap can grow further. Scope is intentionally broad, but additions must connect
to the world's existing simulation and remain independently testable.

## Factory design rules

- **Physical first:** carts, rails, placed machines and their ports should express the
  flow. GUI buttons are useful controls, not the whole automation model.
- **One block, one job:** machines should have small, composable responsibilities rather
  than enormous all-in-one processing menus.
- **No item loss:** full outputs, incompatible materials, interrupted power and unloaded
  chunks pause or buffer work; they never silently delete inventory.
- **Design space over recipe count:** add a new process only when it creates a meaningful
  layout, logistics or power decision.
- **Power is a system:** bluestone charge is a starting energy experiment; future power
  should be routable, storable and visible, with a real cost to automation.

## Still parked

- Hunger textures and hunger mechanics. User wants to defer implementation; food remains
  health restoration only until that system is deliberately revived.
