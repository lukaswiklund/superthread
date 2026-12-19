using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace Superthread.UI
{
    // Times the main thread's per-frame work during the A/B benchmark, split by whether the parallel
    // simulation was on, to show what gets slower when the simulation runs faster. Patched only while
    // the benchmark runs. Times are inclusive, so RenderManager.LateUpdate contains the render managers.
    internal static class MainThreadProfiler
    {
        private const string HarmonyId = "Superthread.Profiler";

        private static readonly Dictionary<MethodBase, int> s_index = new Dictionary<MethodBase, int>();
        private static readonly List<string> s_names = new List<string>();
        private static long[] s_ticks = new long[0];
        private static long[][] s_totals = { new long[0], new long[0] };
        private static readonly int[] s_frames = new int[2];
        private static Thread s_main;
        private static bool s_active;

        public static void Start()
        {
            if (s_active) return;
            s_main = Thread.CurrentThread;
            s_index.Clear();
            s_names.Clear();
            var harmony = new Harmony(HarmonyId);
            var prefix = new HarmonyMethod(typeof(MainThreadProfiler), nameof(Prefix));
            var postfix = new HarmonyMethod(typeof(MainThreadProfiler), nameof(Postfix));
            var watch = Stopwatch.StartNew();
            foreach (var method in Targets())
            {
                if (method == null || s_index.ContainsKey(method)) continue;
                try
                {
                    s_index[method] = s_names.Count;
                    s_names.Add(method.DeclaringType.Name + "." + method.Name);
                    harmony.Patch(method, prefix, postfix);
                }
                catch (Exception e)
                {
                    Log.Warning($"Profiler skipped {method.DeclaringType?.Name}.{method.Name}: {e.Message}");
                }
            }
            s_ticks = new long[s_names.Count];
            s_totals = new[] { new long[s_names.Count], new long[s_names.Count] };
            s_frames[0] = s_frames[1] = 0;
            s_active = true;
            Log.Info($"Main-thread profiler on {s_names.Count} methods ({watch.ElapsedMilliseconds} ms to patch)");
        }

        // Folds the window that just ended into the parallel-on or parallel-off totals.
        public static void EndWindow(bool parallelOn, int renderedFrames)
        {
            if (!s_active) return;
            var total = s_totals[parallelOn ? 1 : 0];
            for (int i = 0; i < s_ticks.Length; i++)
            {
                total[i] += s_ticks[i];
                s_ticks[i] = 0;
            }
            s_frames[parallelOn ? 1 : 0] += renderedFrames;
        }

        // Discards time measured outside a benchmark window (the warm-up).
        public static void ResetWindow() => Array.Clear(s_ticks, 0, s_ticks.Length);

        public static void Stop()
        {
            if (!s_active) return;
            s_active = false;
            new Harmony(HarmonyId).UnpatchAll(HarmonyId);
            if (s_frames[0] == 0 || s_frames[1] == 0) return;

            double toMs = 1000.0 / Stopwatch.Frequency;
            var rows = Enumerable.Range(0, s_names.Count)
                .Select(i => new
                {
                    Name = s_names[i],
                    Off = s_totals[0][i] * toMs / s_frames[0],
                    On = s_totals[1][i] * toMs / s_frames[1],
                })
                .Where(r => r.Off >= 0.05 || r.On >= 0.05)
                .ToList();
            Log.Info("Main-thread time per rendered frame (ms), parallel off -> on, biggest increase first:");
            foreach (var r in rows.OrderByDescending(r => r.On - r.Off).Take(25))
                Log.Info($"  {r.Name}: {r.Off:F2} -> {r.On:F2} ({r.On - r.Off:+0.00;-0.00})");
            Log.Info("Main-thread time per rendered frame (ms), biggest with parallel on:");
            foreach (var r in rows.OrderByDescending(r => r.On).Take(15))
                Log.Info($"  {r.Name}: {r.Off:F2} -> {r.On:F2}");
        }

        private static IEnumerable<MethodBase> Targets()
        {
            yield return AccessTools.Method(typeof(RenderManager), "LateUpdate");
            yield return AccessTools.Method(typeof(SimulationManager), "Update");
            yield return AccessTools.Method(typeof(ThreadingWrapper), nameof(ThreadingWrapper.OnUpdate));
            yield return AccessTools.Method(typeof(RenderGroup), nameof(RenderGroup.Render), new[] { typeof(RenderManager.CameraInfo) });
            yield return AccessTools.Method(typeof(RenderGroup), nameof(RenderGroup.Render), new[] { typeof(int) });
            yield return AccessTools.Method(typeof(MegaRenderGroup), nameof(MegaRenderGroup.Render));

            RenderManager.GetManagers(out var renderables, out int count);
            for (int i = 0; i < count; i++)
            {
                var type = renderables[i]?.GetType();
                if (type == null) continue;
                foreach (var name in new[] { "BeginRenderingImpl", "EndRenderingImpl", "BeginRendering", "EndRendering" })
                {
                    var method = AccessTools.DeclaredMethod(type, name);
                    if (method != null && !method.IsAbstract) yield return method;
                }
            }

            // Every active component's Update and LateUpdate, game and mods alike.
            var seen = new HashSet<Type>();
            foreach (var behaviour in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                var type = behaviour.GetType();
                if (!seen.Add(type) || type.IsGenericType || type.Assembly == typeof(MainThreadProfiler).Assembly) continue;
                string assembly = type.Assembly.GetName().Name;
                if (assembly.StartsWith("UnityEngine", StringComparison.Ordinal)) continue;
                foreach (var name in new[] { "Update", "LateUpdate" })
                {
                    var method = AccessTools.DeclaredMethod(type, name, Type.EmptyTypes);
                    if (method != null && !method.IsAbstract && method.GetMethodBody() != null) yield return method;
                }
            }
        }

        private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

        private static void Postfix(long __state, MethodBase __originalMethod)
        {
            if (!s_active || Thread.CurrentThread != s_main) return;
            if (s_index.TryGetValue(__originalMethod, out int i)) s_ticks[i] += Stopwatch.GetTimestamp() - __state;
        }
    }
}
