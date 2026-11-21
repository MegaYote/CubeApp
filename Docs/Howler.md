# Howler prototype

The Howler is a ground-bound alarm/support enemy. It uses the shared mob collision and A* path
navigation, has no flight or hover behavior, and is not marked hostile: `EntityManager` therefore
never assigns it the player/Steve chase target. `GameWorld` instead offers the strongest loaded
activity-heat chunk within 128 blocks (minimum heat 2.5); the Howler approaches that chunk's center.
The existing attention tracker is the only targeting signal used so far.

When within 2.6 blocks of a hotspot, the Howler enters a 2.25-second `Windup`. A successful hit
during wind-up cancels it and delays another attempt by 4 seconds. Completing the scream starts a
75-second per-Howler cooldown and raises `GameWorld.HowlerScreamed` for future positional audio.
The entity manager also attempts to add at most two zombies on a dark, loaded surface ring 18-28
blocks from the hotspot. A global 22-second pack throttle and the existing zombie category's
total, per-type, and per-chunk caps apply. Unloaded, occupied, or bright spawn cells are rejected.

`HowlerState` (`Idle`, `Seeking`, `Windup`, `Cooldown`) and normalized `HowlerWindupProgress` are
available on the entity and in `MobRenderData` for later animation. The small pure
`HowlerStateMachine` owns all scream timing and interruption transitions.

There is intentionally no Howler art asset in this prototype. `MobRegistry.EnsureHowlerPlaceholder`
maps the Howler ID to the zombie GLB/PNG until the user-authored model and texture are ready; the
placeholder is visually obvious and can be replaced without changing simulation or save IDs. No
dedicated scream audio exists yet; the completion event is the presentation/audio hook. Behavior is
runtime-only and uses the existing mob persistence format (saved type `howler`); no save-version
change is needed. Bluestone/battery behavior is not included.

Run `Cubuild.exe --howler-selftest` to verify the pure state-machine transitions.
