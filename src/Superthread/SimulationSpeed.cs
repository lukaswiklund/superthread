using HarmonyLib;
using UnityEngine;

namespace Superthread
{
    // Speed 3 runs FinalSimulationSpeed (4) simulation frames per 60 Hz tick. The main thread reads the
    // same value to advance animation time, so changing it here keeps visuals and simulation in step.
    internal static class SimulationSpeed
    {
        public static void Patch(Harmony harmony) =>
            harmony.Patch(AccessTools.PropertyGetter(typeof(SimulationManager), nameof(SimulationManager.FinalSimulationSpeed)),
                postfix: new HarmonyMethod(typeof(SimulationSpeed), nameof(Postfix)));

        private static void Postfix(ref int __result)
        {
            // Only speed 3 in a game returns 4; the map editor uses 3 and 9.
            if (__result == 4) __result = Mathf.Clamp(Settings.Current.FastestSpeedFrames, 1, 16);
        }
    }
}
