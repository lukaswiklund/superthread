using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Parallel
{
    // CarAI's step adds to three city-wide traffic counters with plain read-add-write, which loses
    // updates when cars run on several threads (the traffic flow percentage and vehicle count would
    // drop). This rewrites "manager.F = manager.F + x" into an atomic add of x.
    internal static class AtomicCounters
    {
        private static readonly FieldInfo TotalTrafficFlow = AccessTools.Field(typeof(VehicleManager), nameof(VehicleManager.m_totalTrafficFlow));
        private static readonly FieldInfo MaxTrafficFlow = AccessTools.Field(typeof(VehicleManager), nameof(VehicleManager.m_maxTrafficFlow));
        private static readonly FieldInfo TempVehicleCount = AccessTools.Field(typeof(VehicleManager), nameof(VehicleManager.m_tempVehicleCount));

        public static void Patch(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(CarAI), nameof(CarAI.SimulationStep), new[]
            {
                typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(Vehicle.Frame).MakeByRefType(),
                typeof(ushort), typeof(Vehicle).MakeByRefType(), typeof(int),
            });
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(AtomicCounters), nameof(Transpiler)));
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = instructions.ToList();
            // The copy constructor keeps labels and exception blocks; Clone() drops them.
            var code = original.Select(i => new CodeInstruction(i)).ToList();
            var fields = new Dictionary<FieldInfo, MethodInfo>
            {
                { TotalTrafficFlow, AccessTools.Method(typeof(AtomicCounters), nameof(AddTotalTrafficFlow)) },
                { MaxTrafficFlow, AccessTools.Method(typeof(AtomicCounters), nameof(AddMaxTrafficFlow)) },
                { TempVehicleCount, AccessTools.Method(typeof(AtomicCounters), nameof(AddTempVehicleCount)) },
            };

            int rewritten = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Ldfld || !(code[i].operand is FieldInfo field) || !fields.TryGetValue(field, out var adder)) continue;
                int store = -1;
                for (int j = i + 1; j < code.Count && j <= i + 16; j++)
                {
                    if (code[j].operand as FieldInfo != field) continue;
                    if (code[j].opcode == OpCodes.Stfld && code[j - 1].opcode == OpCodes.Add) store = j;
                    break;
                }
                if (store < 0)
                {
                    Log.Warning($"CarAI counter {field.Name} has an unexpected shape; leaving the counters as they are");
                    return original;
                }
                // Keep the manager reference on the stack and start the sum at zero, so the add
                // leaves just the increment for the atomic helper.
                var pop = new CodeInstruction(OpCodes.Pop) { labels = code[i].labels, blocks = code[i].blocks };
                code[i] = new CodeInstruction(OpCodes.Ldc_I4_0);
                code.Insert(i, pop);
                store++;
                code[store] = new CodeInstruction(OpCodes.Call, adder) { labels = code[store].labels, blocks = code[store].blocks };
                rewritten++;
            }
            if (rewritten != 4)
            {
                Log.Warning($"Found {rewritten} CarAI counter updates instead of 4; leaving the counters as they are");
                return original;
            }
            return code;
        }

        private static unsafe void AddTotalTrafficFlow(VehicleManager manager, uint delta)
        {
            fixed (uint* p = &manager.m_totalTrafficFlow) Interlocked.Add(ref *(int*)p, (int)delta);
        }

        private static unsafe void AddMaxTrafficFlow(VehicleManager manager, uint delta)
        {
            fixed (uint* p = &manager.m_maxTrafficFlow) Interlocked.Add(ref *(int*)p, (int)delta);
        }

        private static unsafe void AddTempVehicleCount(VehicleManager manager, uint delta)
        {
            fixed (uint* p = &manager.m_tempVehicleCount) Interlocked.Add(ref *(int*)p, (int)delta);
        }
    }
}
