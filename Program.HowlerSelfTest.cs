using System;

namespace Cubuild
{
    public sealed partial class Program
    {
        private static void RunHowlerSelfTest()
        {
            var alarmCategory = SpawnTable.LoadDefault().Find(category => category.Id == "alarm");
            if (alarmCategory == null || alarmCategory.MaxTotal != 1 || alarmCategory.MaxPerType != 1
                || alarmCategory.MaxPerChunk != 1 || alarmCategory.SpawnInterval != 60.0
                || alarmCategory.YMode != SpawnYMode.Surface
                || alarmCategory.Rules.Count != 1 || alarmCategory.Rules[0].MobId != "howler")
                throw new Exception("Howler natural-spawn category is missing or its caps changed.");

            if (HowlerSpawnPolicy.CanSpawn(null, 0, 0f))
                throw new Exception("Howler spawned without an available hotspot.");
            if (HowlerSpawnPolicy.IsEstablishedHotspot(HowlerSpawnPolicy.HotspotHeatThreshold - 0.01)
                || !HowlerSpawnPolicy.IsEstablishedHotspot(HowlerSpawnPolicy.HotspotHeatThreshold))
                throw new Exception("Howler hotspot heat threshold is not enforced.");
            var eligibleHotspot = new Point3D(0, 64, 0);
            if (HowlerSpawnPolicy.CanSpawn(eligibleHotspot, 1, 0f)
                || HowlerSpawnPolicy.CanSpawn(eligibleHotspot, 0, 1f)
                || !HowlerSpawnPolicy.CanSpawn(eligibleHotspot, 0, 0f))
                throw new Exception("Howler active-count or global-cooldown gate failed.");

            var machine = new HowlerStateMachine();
            machine.Update(0.1f, hasTarget: true, targetDistance: 12.0, interrupted: false);
            if (machine.State != HowlerState.Seeking) throw new Exception("Howler did not seek an available hotspot.");

            machine.Update(0.25f, hasTarget: true, targetDistance: 1.0, interrupted: false);
            if (machine.State != HowlerState.Windup || machine.WindupProgress <= 0f)
                throw new Exception("Howler did not begin a measurable scream wind-up in range.");

            machine.Update(0.1f, hasTarget: true, targetDistance: 1.0, interrupted: true);
            if (machine.State != HowlerState.Seeking || machine.WindupProgress != 0f)
                throw new Exception("Damage did not interrupt and clear the wind-up.");

            machine.Update(1f, hasTarget: true, targetDistance: 1.0, interrupted: false);
            if (machine.State != HowlerState.Seeking)
                throw new Exception("Interrupted Howler retried before its short retry delay elapsed.");

            int screams = 0;
            for (int i = 0; i < 32; i++)
                if (machine.Update(0.25f, hasTarget: true, targetDistance: 1.0, interrupted: false)) screams++;
            if (screams != 1 || machine.State != HowlerState.Cooldown)
                throw new Exception("Completed wind-up did not emit exactly one completed scream state.");
            if (machine.Update(0.25f, hasTarget: true, targetDistance: 1.0, interrupted: false))
                throw new Exception("Howler screamed again during cooldown.");

            var lostTarget = new HowlerStateMachine();
            lostTarget.Update(0.1f, hasTarget: true, targetDistance: 1.0, interrupted: false);
            lostTarget.Update(0.1f, hasTarget: false, targetDistance: double.PositiveInfinity, interrupted: false);
            if (lostTarget.State != HowlerState.Idle)
                throw new Exception("Losing the activity target did not cancel wind-up.");

            Console.WriteLine("Howler self-test passed (hotspot gating, threshold, active cap, global cooldown, wind-up, interruption, retry, target loss).");
        }
    }
}
