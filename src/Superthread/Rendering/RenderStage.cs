using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Superthread.Threading;
using UnityEngine;
using ThreadPriority = System.Threading.ThreadPriority;

namespace Superthread.Rendering
{
    // Works out which vehicles are visible, and where, on worker threads while the main thread draws
    // what comes before them. Starts when the frame's camera is known; the vehicle manager's render
    // loop picks up the results. Only the main thread calls the drawing API.
    internal static class RenderStage
    {
        private static WorkerPool s_pool;
        private static bool s_running;

        public static void Patch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(RenderManager), nameof(RenderManager.UpdateCameraInfo)),
                postfix: new HarmonyMethod(typeof(RenderStage), nameof(CameraReady)) { priority = Priority.Last });
            VehicleRendering.Patch(harmony);
            UiRendering.Patch(harmony);
        }

        public static void Start()
        {
            Stop();
            UiRendering.Prepare();
            VehicleRendering.Prepare();
            if (!VehicleRendering.Available) return;
            // Normal priority: the jobs are short and the main thread waits for them.
            s_pool = new WorkerPool(Settings.ResolveRenderThreads(), "Superthread render worker", ThreadPriority.Normal, spinIterations: 0);
        }

        public static void Stop()
        {
            Finish();
            s_pool?.Dispose();
            s_pool = null;
            VehicleRendering.Release();
        }

        private static void CameraReady(RenderManager __instance)
        {
            Finish();
            if (s_pool == null || !Settings.Current.FastRendering || !VehicleRendering.Begin(__instance.CurrentCameraInfo)) return;
            s_running = true;
            s_pool.Start(VehicleRendering.Work);
        }

        public static bool Finish()
        {
            if (!s_running) return false;
            s_running = false;
            try
            {
                s_pool.Finish();
                return true;
            }
            catch (Exception e)
            {
                Log.Exception("Parallel rendering failed; the game draws vehicles itself from now on", e);
                s_pool.Dispose();
                s_pool = null;
                return false;
            }
        }

        // The game's version of a method can only be replaced when no unreviewed mod changes it.
        public static bool IsPatchedByOthers(MethodBase method, params string[] reviewed)
        {
            var info = Harmony.GetPatchInfo(method);
            if (info == null) return false;
            var owners = info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Select(p => p.PatchMethod.DeclaringType?.Assembly)
                .Where(a => a != null && a != typeof(RenderStage).Assembly)
                .Select(a => a.GetName().Name)
                .Where(name => !reviewed.Contains(name))
                .Distinct().ToArray();
            if (owners.Length == 0) return false;
            Log.Info($"{method.DeclaringType?.Name}.{method.Name} is patched by {string.Join(", ", owners)}; the game's own rendering is used for it");
            return true;
        }
    }
}
