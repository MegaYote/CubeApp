# Bluestone battery experiment

This is a first playable battery using existing data only: a placed **shimmerrock** stores charge
in its chunk metadata byte, and one **bluestone** crystal charges it. No block catalog ID or save
migration is needed. Shimmerrock emits the stored metadata level as block light, from 1 to 15.

## Balance constants

- Maximum charge / block-light emission: **15**.
- Charge crystal cost: **1 bluestone** per charge; creative mode is free.
- Decay: **1 charge every 1,800 simulation ticks** (20 TPS × 90 seconds), starting from the
  most recent charge or recharge. A full charge lasts about **22.5 minutes** before going dark.
- Recharging a partially drained battery returns it to 15 and restarts the 90-second interval.
- Full batteries and targets without a bluestone are rejected without consuming a crystal.
- An unloaded battery keeps a future scheduled wake-up and only changes while its chunk is loaded.

## Manual smoke tests

1. Build shimmerrock, place it, hold bluestone, and right-click the placed block. Confirm the
   toast reports `15/15`, nearby emitted light brightens, and exactly one survival crystal is used.
2. Right-click a fully charged shimmerrock again. Confirm the `fully charged` toast appears and
   no bluestone is consumed. Right-click another block with bluestone and confirm it is unchanged.
3. Wait 90 seconds of simulation time (or use a debugger to advance 1,800 scheduler ticks). Confirm
   emission decreases by one and the block remains lit; after 22.5 minutes it reaches zero and goes
   dark. Recharge a partially drained rock and confirm it returns to 15 with a fresh delay.
4. Charge a battery beside a chunk boundary and confirm adjacent chunk light updates both when
   charging and when charge decays to zero.
5. Save/load with a charged battery before its next decay. Confirm metadata is still stored and
   the existing pending-tick save data resumes scheduled decay.

## Automated verification

Run `dotnet build CubeApp.csproj --no-restore`. The project has no separate test project; the
manual checks above cover interaction, resource handling, metadata persistence, tick timing, and
cross-chunk relighting.
