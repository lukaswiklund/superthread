using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using CitiesHarmony.API;
using HarmonyLib;
using Superthread.Threading;
using UnityEngine;
using ThreadPriority = System.Threading.ThreadPriority;

namespace Superthread.Rendering
{
    // Works out what is visible, and where, on worker threads while the main thread draws what comes
    // first. Starts when the frame's camera is known; the managers' render loops pick up the results.
    // Only the main thread calls the drawing API.
    internal static unsafe class RenderStage
    {
        private enum State
        {
            Idle,
            Running,
            Done,
        }

        private static readonly Action Job = Work;

        // The methods whose patches decided what the workers may do, and who had patched them.
        private static readonly Dictionary<MethodBase, string> Checked = new Dictionary<MethodBase, string>();

        private static bool s_started;
        private static WorkerPool s_pool;
        private static State s_state;
        private static View s_view;

        // One per thread, the main thread included.
        private static Scenery.ItemList[] s_lists;
        private static int s_nextList;

        public static bool Active => s_state != State.Idle;

        // Whether the workers' results can be used, after waiting for the workers if need be.
        public static bool Ready => s_state == State.Done || (s_state == State.Running && Finish());

        public static void Patch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(RenderManager), nameof(RenderManager.UpdateCameraInfo)),
                postfix: new HarmonyMethod(typeof(RenderStage), nameof(CameraReady)) { priority = Priority.Last });
            VehicleRendering.Patch(harmony);
            BuildingRendering.Patch(harmony);
            RoadRendering.Patch(harmony);
            UiRendering.Patch(harmony);
        }

        public static void Start()
        {
            Stop();
            if (!HarmonyHelper.IsHarmonyInstalled || !Patcher.Patched) return;
            s_started = true;
            UiRendering.Prepare();
            VehicleRendering.Prepare();
            if (Scenery.Prepare())
            {
                BuildingRendering.Prepare();
                RoadRendering.Prepare();
            }
            if (!VehicleRendering.Available && !BuildingRendering.Available && !RoadRendering.Available) return;
            // Normal priority: the jobs are short and the main thread waits for them.
            s_pool = new WorkerPool(Settings.ResolveRenderThreads(), "Superthread render worker", ThreadPriority.Normal, spinIterations: 0);
            s_lists = new Scenery.ItemList[s_pool.Count + 1];
            for (int i = 0; i < s_lists.Length; i++) s_lists[i] = new Scenery.ItemList();
        }

        // Some mods patch only after the city has loaded.
        public static void CheckPatches()
        {
            if (s_started && Checked.Any(c => OtherPatches(c.Key) != c.Value)) Start();
        }

        public static void Stop()
        {
            // Without Harmony the classes below cannot even be loaded.
            if (!s_started) return;
            s_started = false;
            Checked.Clear();
            if (s_state == State.Running) Finish();
            s_state = State.Idle;
            s_pool?.Dispose();
            s_pool = null;
            s_lists = null;
            VehicleRendering.Release();
            BuildingRendering.Release();
            RoadRendering.Release();
            Scenery.Release();
        }

        private static void CameraReady(RenderManager __instance)
        {
            if (s_state == State.Running) Finish();
            s_state = State.Idle;
            if (s_pool == null || !Settings.Current.FastRendering) return;
            s_view = new View(__instance.CurrentCameraInfo);
            foreach (var list in s_lists) list.Count = 0;
            s_nextList = 0;
            if (BuildingRendering.Available) BuildingRendering.Begin();
            if (RoadRendering.Available) RoadRendering.Begin();
            if (VehicleRendering.Available) VehicleRendering.Begin();
            s_state = State.Running;
            s_pool.Start(Job);
        }

        private static void Work()
        {
            var view = s_view;
            var list = s_lists[Interlocked.Increment(ref s_nextList) - 1];
            if (BuildingRendering.Available) BuildingRendering.Work(&view, list);
            if (RoadRendering.Available) RoadRendering.Work(&view, list);
            if (VehicleRendering.Available) VehicleRendering.Work(&view);
        }

        private static bool Finish()
        {
            try
            {
                s_pool.Finish();
                s_state = State.Done;
                return true;
            }
            catch (Exception e)
            {
                Log.Exception("Parallel rendering failed; the game draws everything itself from now on", e);
                s_state = State.Idle;
                s_pool.Dispose();
                s_pool = null;
                return false;
            }
        }

        // The game's version of a method can only be replaced when no unreviewed mod changes it.
        public static bool IsPatchedByOthers(MethodBase method, params string[] reviewed)
        {
            string owners = Checked[method] = OtherPatches(method);
            if (owners == "" || reviewed.Contains(owners)) return false;
            Log.Info($"{method.DeclaringType?.Name}.{method.Name} is patched by {owners}; the game's own rendering is used for it");
            return true;
        }

        private static string OtherPatches(MethodBase method)
        {
            var info = Harmony.GetPatchInfo(method);
            if (info == null) return "";
            return string.Join(", ", info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Select(p => p.PatchMethod.DeclaringType?.Assembly)
                .Where(a => a != null && a != typeof(RenderStage).Assembly)
                .Select(a => a.GetName().Name)
                .Distinct().ToArray());
        }
    }
}
