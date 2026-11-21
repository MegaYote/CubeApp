# Parked Ideas

Ideas we like but are not building yet. Keep them here so they survive session resets.

---

## Bluestone battery / charge crystal

**Status:** parked (2026-11-20). Not implemented; no gameplay changes made.

**Identity:** Bluestone is the game's energy-storage material — a crystal lattice that
holds a charge. Not a generator; a battery.

**Core loop:** mine bluestone → refine at a forge → charge it from heat → spend the
charge on mechanisms → recharge.

**Charge sources (proposed):**
- Running kiln or forge (heat) — primary, ties into existing stations.
- Later: kinetic energy from carts on rails, or daylight.

**Consumers (proposed):**
- **Shimmerrock lamp** — first consumer. Glows blue when adjacent to a charged
  bluestone block; brightness scales with charge; drains slowly. Doubles as a
  world-space charge gauge.
- Powered rails — boost carts/locomotives.
- Automatic doors.
- Electrified spikes / armed bombs.
- Bluestone tools holding a charge for a burst (secondary use).

**Battery form:** undecided. Two candidates:
1. **Placed bluestone block** — charge stored in block metadata, charges next to a
   running kiln/forge, powers adjacent mechanisms. No inventory refactor.
2. **Portable charged crystal** — charge stored on the item, right-click mechanisms
   to transfer. Needs an inventory charge/durability field and save support.

**Suggested first slice (if revived):**
- Placed bluestone block charges when adjacent to an actively running kiln/forge.
- Shimmerrock adjacent to it glows and drains charge.
- Fake the glow first (brighten the block / draw a halo), then wire real dynamic
  block light into `ChunkLighting` if the feel is good.
- Keep the battery form open until the lamp feels right.

**Open questions:**
- Save charge state, or make batteries runtime-only?
- Dynamic light emission by block metadata (lighting currently uses static
  `lightEmission` per block id).
- Drain/charge rates and capacity.
- Does breaking a charged battery lose the charge or drop a charged item?
