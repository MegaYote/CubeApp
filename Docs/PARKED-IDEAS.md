# Historical / Parked Ideas

Ideas captured while the original branch was in development. The battery and Howler
were revived for the Alternate Timeline branch on 2026-11-21; the original game remains
unchanged. See `Docs/ALTERNATE-TIMELINE.md` for the active direction.

---

## Bluestone battery / charge crystal

**Status:** revived in `experimental/alternate-timeline` (2026-11-21). Do not backport
without a separate design decision.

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

**Original battery-form ideas:**
1. **Placed bluestone block** — charge stored in block metadata, charges next to a
   running kiln/forge, powers adjacent mechanisms. No inventory refactor.
2. **Portable charged crystal** — charge stored on the item, right-click mechanisms
   to transfer. Needs an inventory charge/durability field and save support.

**First prototype direction (subject to playtest):**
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

---

## Howler alarm/support enemy

**Status:** revived in `experimental/alternate-timeline` (2026-11-21). Do not backport
without a separate design decision.

**Role:** a rare ground-bound support threat that targets a heavily used settlement,
climbs terrain to reach a real perch, and calls existing zombies with an interruptible
scream. It does not fly, hover, break blocks, or commit to chasing the player. Its
appearance is user-designed; implementation should use placeholder assets until those
are ready.
