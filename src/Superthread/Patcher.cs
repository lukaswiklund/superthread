using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Superthread.Parallel;
using Superthread.Pathfinding;
using Superthread.Rendering;
using HarmonyLib;
using UnityEngine;

namespace Superthread
{
    internal static class Patcher
    {
        private const string HarmonyId = "Superthread";

        private static int s_vehicleDeferrals;
        private static int s_citizenDeferrals;

        private static readonly MethodInfo VehicleLoop = AccessTools.Method(typeof(VehicleManager), "SimulationStepImpl");
        private static readonly MethodInfo CitizenLoop = AccessTools.Method(typeof(CitizenManager), "SimulationStepImpl");

        public static bool Patched { get; private set; }

        public static bool DeferralInstalled => s_vehicleDeferrals > 0 || s_citizenDeferrals > 0;

        // The loops we rewrite run on the simulation thread only, so other mods' patches on them
        // do not affect what runs in parallel.
        public static bool IsOwnTarget(MethodBase method) =>
            method == VehicleLoop || method == CitizenLoop || method.Name == "SimulationStepImpl" && typeof(PathManager).IsAssignableFrom(method.DeclaringType);

        public static void PatchAll()
        {
            if (Patched) return;
            Patched = true;
            var harmony = new Harmony(HarmonyId);

            harmony.Patch(VehicleLoop,
                prefix: new HarmonyMethod(typeof(Patcher), nameof(VehicleLoopPrefix)),
                postfix: new HarmonyMethod(typeof(Patcher), nameof(VehicleLoopPostfix)),
                transpiler: new HarmonyMethod(typeof(Patcher), nameof(VehicleLoopTranspiler)));
            harmony.Patch(CitizenLoop,
                prefix: new HarmonyMethod(typeof(Patcher), nameof(CitizenLoopPrefix)),
                postfix: new HarmonyMethod(typeof(Patcher), nameof(CitizenLoopPostfix)),
                transpiler: new HarmonyMethod(typeof(Patcher), nameof(CitizenLoopTranspiler)));
            if (s_vehicleDeferrals != 1 || s_citizenDeferrals != 1)
                Log.Warning($"Unexpected simulation loop shape: {s_vehicleDeferrals} vehicle and {s_citizenDeferrals} citizen call sites rewritten");

            AtomicCounters.Patch(harmony);

            InstallLocks(harmony, LockPoints.Collect());

            PathfindThrottling.Patch(harmony);
            SimulationSpeed.Patch(harmony);
            ImmaterialStage.Patch(harmony);
            RenderStage.Patch(harmony);
        }

        // Not before every mod is enabled: patching a method runs its class's static constructor, and
        // TM:PE's sizes its vehicle array to the game's there. More Vehicles enlarges the game's when it
        // is enabled, so an earlier TM:PE array is too short and simulation steps fail with index errors.
        public static void PatchTmpe()
        {
            if (!Patched || LockPoints.LockedTmpe != null) return;
            var harmony = new Harmony(HarmonyId);
            InstallLocks(harmony, LockPoints.CollectTmpe());
            PathfindThrottling.PatchTmpe(harmony);
        }

        private static void InstallLocks(Harmony harmony, List<MethodBase> methods)
        {
            if (methods.Count == 0) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int locked = 0, failed = 0;
            var prefix = new HarmonyMethod(typeof(LockPoints), nameof(LockPoints.Prefix));
            var finalizer = new HarmonyMethod(typeof(LockPoints), nameof(LockPoints.Finalizer));
            foreach (var method in methods)
            {
                try
                {
                    harmony.Patch(method, prefix: prefix, finalizer: finalizer);
                    locked++;
                }
                catch (Exception e)
                {
                    failed++;
                    Log.Warning($"Could not add lock to {method.DeclaringType?.FullName}.{method.Name}: {e.Message}");
                }
            }
            Log.Info($"Lock points installed on {locked} methods in {watch.ElapsedMilliseconds} ms" + (failed > 0 ? $", {failed} failed" : ""));
        }

        public static void UnpatchAll()
        {
            if (!Patched) return;
            new Harmony(HarmonyId).UnpatchAll(HarmonyId);
            Patched = false;
            s_vehicleDeferrals = 0;
            s_citizenDeferrals = 0;
        }

        private static void VehicleLoopPrefix() => VehicleStage.Instance.Begin();

        private static void VehicleLoopPostfix() => VehicleStage.Instance.Flush();

        private static void CitizenLoopPrefix() => CitizenInstanceStage.Instance.Begin();

        private static void CitizenLoopPostfix() => CitizenInstanceStage.Instance.Flush();

        private static IEnumerable<CodeInstruction> VehicleLoopTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var target = AccessTools.Method(typeof(VehicleAI), nameof(VehicleAI.SimulationStep),
                new[] { typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(Vector3) });
            var replacement = AccessTools.Method(typeof(VehicleStage), nameof(VehicleStage.Defer));
            return Redirect(instructions, m => m == target, replacement, out s_vehicleDeferrals);
        }

        private static IEnumerable<CodeInstruction> CitizenLoopTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var target = AccessTools.Method(typeof(CitizenAI), nameof(CitizenAI.SimulationStep),
                new[] { typeof(ushort), typeof(CitizenInstance).MakeByRefType(), typeof(Vector3) });
            var replacement = AccessTools.Method(typeof(CitizenInstanceStage), nameof(CitizenInstanceStage.Defer));
            return Redirect(instructions, m => m == target, replacement, out s_citizenDeferrals);
        }

        public static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions, Func<MethodInfo, bool> target, MethodInfo replacement, out int count)
        {
            var list = instructions.ToList();
            count = 0;
            foreach (var instruction in list)
            {
                if ((instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call) && instruction.operand is MethodInfo method && target(method))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                    count++;
                }
            }
            return list;
        }
    }
}
