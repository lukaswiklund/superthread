using System;
using System.Reflection;
using ColossalFramework;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Pathfinding
{
    // The game starts at most 4 pathfinding threads (TM:PE at most 10). Each PathFind component starts
    // its own thread in Awake, so adding components to the path manager's object adds threads.
    internal static class PathfindThreads
    {
        private static readonly FieldInfo PathfindsField = AccessTools.Field(typeof(PathManager), "m_pathfinds");

        public static int Count { get; private set; }

        // Main thread only (AddComponent).
        public static void Apply()
        {
            try
            {
                var manager = Singleton<PathManager>.instance;
                if (manager == null || !(PathfindsField.GetValue(manager) is PathFind[] current) || current.Length == 0) return;
                Count = current.Length;
                int wanted = Settings.Current.ResolvePathfindThreads(current.Length);
                if (wanted <= current.Length) return;

                // TM:PE keeps its own CustomPathFind[] next to m_pathfinds and needs the same element type.
                var elementType = current[0].GetType();
                var replacementField = AccessTools.Field(manager.GetType(), "_replacementPathFinds");
                var bigger = Array.CreateInstance(elementType, wanted);
                Array.Copy(current, bigger, current.Length);
                lock (manager.m_bufferLock)
                {
                    for (int i = current.Length; i < wanted; i++) bigger.SetValue(manager.gameObject.AddComponent(elementType), i);
                    // Growing is safe for readers that hold the old array: every old index stays valid.
                    replacementField?.SetValue(manager, bigger);
                    PathfindsField.SetValue(manager, bigger);
                }
                var multiplier = AccessTools.Field(manager.GetType(), "simSleepMultiplier_");
                var best = AccessTools.Method(manager.GetType(), "CalculateBestSimSleepMultiplier");
                if (multiplier != null && best != null) multiplier.SetValue(manager, best.Invoke(manager, new object[] { wanted }));
                Log.Info($"Pathfinding threads: {current.Length} -> {wanted}");
                Count = wanted;
            }
            catch (Exception e)
            {
                Log.Exception("Could not add pathfinding threads", e);
            }
        }
    }
}
