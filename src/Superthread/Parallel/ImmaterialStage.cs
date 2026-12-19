using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Superthread.Threading;
using ColossalFramework;
using HarmonyLib;

namespace Superthread.Parallel
{
    // ImmaterialResourceManager recalculates one row of its grid each frame (two rows of a larger grid
    // with 81 Tiles 2): land value, coverage and the rest for every cell, from that cell's own data
    // only. Before the game's loop runs, those cells are calculated on the worker pool; the loop then
    // takes each cell's result from the cache instead of calculating it, in its usual order.
    internal static class ImmaterialStage
    {
        private delegate bool Calculate(int x, int z, ushort[] buffer, int[] global, ushort[] target, int index);

        private const int Fields = 35;
        private const int Chunk = 16;
        private const string ExpandedType = "EightyOne2.Patches.ImmaterialResourceManagerPatches";

        public static readonly StageStats Stats = new StageStats();

        private static Calculate s_vanilla;
        private static Calculate s_expanded;
        private static int s_vanillaSites;
        private static int s_expandedSites;
        private static bool s_disabled;

        // Per cell: 0 = not calculated ahead, 1 = calculated and unchanged, 2 = calculated and changed.
        private static byte[] s_cached = new byte[0];
        private static bool s_cacheActive;
        private static int s_hits;

        private static Calculate s_calculate;
        private static int s_resolution;
        private static int s_start;
        private static int s_count;
        private static int s_next;
        private static ushort[] s_temp;
        private static ushort[] s_final;
        private static int[] s_global;
        private static Exception s_error;
        private static int s_locks;
        private static readonly Action Job = Work;
        private static readonly Stopwatch Watch = new Stopwatch();

        public static void Patch(Harmony harmony)
        {
            var step = AccessTools.Method(typeof(ImmaterialResourceManager), "SimulationStepImpl");
            s_vanilla = Bind(AccessTools.Method(typeof(ImmaterialResourceManager), "CalculateLocalResources"));
            if (s_vanilla == null)
            {
                Log.Warning("ImmaterialResourceManager.CalculateLocalResources has an unexpected signature; land value stays one-by-one");
                return;
            }
            harmony.Patch(step,
                prefix: new HarmonyMethod(typeof(ImmaterialStage), nameof(Prefix)),
                finalizer: new HarmonyMethod(typeof(ImmaterialStage), nameof(Finalizer)),
                transpiler: new HarmonyMethod(typeof(ImmaterialStage), nameof(VanillaTranspiler)));

            // 81 Tiles 2 replaces the step with its own copy for the 450-cell grid.
            var expanded = AccessTools.TypeByName(ExpandedType);
            if (expanded == null) return;
            s_expanded = Bind(AccessTools.Method(expanded, "CalculateLocalResources"));
            var expandedStep = AccessTools.Method(expanded, "SimulationStepImpl");
            if (s_expanded != null && expandedStep != null)
                harmony.Patch(expandedStep, transpiler: new HarmonyMethod(typeof(ImmaterialStage), nameof(ExpandedTranspiler)));
        }

        private static Calculate Bind(MethodInfo method) =>
            method == null ? null : (Calculate)Delegate.CreateDelegate(typeof(Calculate), method, false);

        private static IEnumerable<CodeInstruction> VanillaTranspiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.Redirect(instructions, m => m.Name == "CalculateLocalResources" && m.DeclaringType == typeof(ImmaterialResourceManager),
                AccessTools.Method(typeof(ImmaterialStage), nameof(VanillaLookup)), out s_vanillaSites);

        private static IEnumerable<CodeInstruction> ExpandedTranspiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.Redirect(instructions, m => m.Name == "CalculateLocalResources" && m.DeclaringType?.FullName == ExpandedType,
                AccessTools.Method(typeof(ImmaterialStage), nameof(ExpandedLookup)), out s_expandedSites);

        public static bool VanillaLookup(int x, int z, ushort[] buffer, int[] global, ushort[] target, int index) =>
            TakeCached(index) ?? s_vanilla(x, z, buffer, global, target, index);

        public static bool ExpandedLookup(int x, int z, ushort[] buffer, int[] global, ushort[] target, int index) =>
            TakeCached(index) ?? s_expanded(x, z, buffer, global, target, index);

        private static bool? TakeCached(int index)
        {
            if (!s_cacheActive) return null;
            int cell = index / Fields;
            byte state = s_cached[cell];
            if (state == 0) return null;
            s_cached[cell] = 0;
            s_hits++;
            return state == 2;
        }

        private static void Prefix(int subStep, ushort[] ___m_localTempResources, ushort[] ___m_localFinalResources, int[] ___m_globalFinalResources)
        {
            if (subStep == 0 || subStep == 1000 || s_disabled || !Engine.Active || Engine.Bypass ||
                !Settings.Current.ParallelImmaterial || !SafetyPolicy.Current.Immaterial) return;

            // The grid size tells which loop runs: the game's (256 cells, one row per frame) or
            // 81 Tiles 2's (450 cells, two rows per frame, nothing in the last 31 frames of 256).
            int frame = (int)(Singleton<SimulationManager>.instance.m_currentFrameIndex & 0xFF);
            int cells = ___m_localFinalResources.Length / Fields;
            int rows;
            if (cells == 256 * 256 && s_vanillaSites == 1)
            {
                s_resolution = 256;
                s_calculate = s_vanilla;
                rows = 1;
                s_start = frame * 256;
            }
            else if (cells == 450 * 450 && s_expandedSites == 1)
            {
                s_resolution = 450;
                s_calculate = s_expanded;
                rows = frame * 2 + 1 < 450 ? 2 : 0;
                s_start = frame * 2 * 450;
            }
            else
            {
                return;
            }
            s_count = rows * s_resolution;
            if (s_count == 0) return;

            Watch.Reset();
            Watch.Start();
            if (s_cached.Length != cells) s_cached = new byte[cells];
            s_temp = ___m_localTempResources;
            s_final = ___m_localFinalResources;
            s_global = ___m_globalFinalResources;
            s_next = 0;
            s_error = null;
            s_locks = 0;

            // Engine.Stop waits while InBatch is set, so publish it before looking at the pool.
            Engine.InBatch = true;
            Thread.MemoryBarrier();
            try
            {
                var pool = Engine.Active ? Engine.Pool : null;
                if (pool == null) return;
                pool.Run(Job);
            }
            catch (Exception e)
            {
                s_error = s_error ?? e;
            }
            finally
            {
                Engine.InBatch = false;
                s_temp = s_final = null;
                s_global = null;
            }

            // Cells calculated before an error keep their result; the loop calculates the rest itself.
            s_hits = 0;
            s_cacheActive = true;
            if (s_error != null)
            {
                s_disabled = true;
                Log.Exception("Parallel land value update failed; it stays one-by-one until the city is reloaded", s_error);
            }
            Watch.Stop();
            Stats.Record(s_count, s_count, 0, s_locks, Watch.ElapsedTicks);
        }

        private static void Finalizer()
        {
            if (!s_cacheActive) return;
            s_cacheActive = false;
            for (int k = 0; k < s_count; k++) s_cached[s_start + k] = 0;
            // A loop that bypasses the lookups (another mod replacing the step) calculates every cell
            // again and adds it to its district twice; stop calculating ahead before that can repeat.
            if (s_hits == 0 && !s_disabled)
            {
                s_disabled = true;
                Log.Warning("The land value loop did not use the cells calculated in parallel; it stays one-by-one until the city is reloaded");
            }
        }

        private static void Work()
        {
            WorldLock.EnterParallel();
            try
            {
                int resolution = s_resolution;
                while (true)
                {
                    int first = Interlocked.Add(ref s_next, Chunk) - Chunk;
                    if (first >= s_count) break;
                    int end = Math.Min(first + Chunk, s_count);
                    for (int k = first; k < end; k++)
                    {
                        int cell = s_start + k;
                        bool changed = s_calculate(cell % resolution, cell / resolution, s_temp, s_global, s_final, cell * Fields);
                        s_cached[cell] = changed ? (byte)2 : (byte)1;
                    }
                }
            }
            catch (Exception e)
            {
                Interlocked.CompareExchange(ref s_error, e, null);
            }
            finally
            {
                Interlocked.Add(ref s_locks, WorldLock.ExitParallel());
            }
        }

        public static void Reset() => s_disabled = false;
    }
}
