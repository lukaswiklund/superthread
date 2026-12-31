using System.Reflection;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Pathfinding
{
    // PathManager.SimulationStepImpl (and TM:PE's replacement) puts the simulation thread to sleep
    // whenever a pathfinder has 100+ requests queued, for up to tens of milliseconds per frame. In a
    // big city that cap, not the simulation work, often sets the simulation speed.
    internal static class PathfindThrottling
    {
        // Requests queued on the busiest pathfinder; vanilla starts sleeping at 100, TM:PE at 50 per thread.
        private const int BalancedThreshold = 1000;

        private static readonly FieldInfo PathfindsField = AccessTools.Field(typeof(PathManager), "m_pathfinds");

        public static int MaxQueue { get; private set; }

        public static void Patch(Harmony harmony) =>
            harmony.Patch(AccessTools.Method(typeof(PathManager), "SimulationStepImpl"), prefix: new HarmonyMethod(typeof(PathfindThrottling), nameof(Prefix)));

        public static void PatchTmpe(Harmony harmony)
        {
            var tmpe = AccessTools.TypeByName("TrafficManager.Custom.PathFinding.CustomPathManager");
            var tmpeStep = tmpe == null ? null : AccessTools.DeclaredMethod(tmpe, "SimulationStepImpl");
            if (tmpeStep != null) harmony.Patch(tmpeStep, prefix: new HarmonyMethod(typeof(PathfindThrottling), nameof(Prefix)));
        }

        private static bool Prefix(PathManager __instance)
        {
            var mode = Settings.Current.PathfindThrottle;
            var pathfinds = PathfindsField.GetValue(__instance) as PathFind[];
            int max = 0;
            if (pathfinds != null)
            {
                for (int i = 0; i < pathfinds.Length; i++) max = Mathf.Max(max, pathfinds[i].m_queuedPathFindCount);
            }
            MaxQueue = max;
            if (mode == PathfindThrottle.Vanilla) return true;
            // Still back off when pathfinding falls far behind, so vehicles do not wait minutes for routes.
            if (mode == PathfindThrottle.Balanced && max >= BalancedThreshold) Thread.Sleep(1);
            return false;
        }
    }
}
