using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Superthread.Parallel
{
    // Decides which AI types may run on worker threads. Only the exact vanilla types below qualify:
    // their per-step code was checked (by call-graph analysis of Assembly-CSharp and TM:PE 11.9.4)
    // to write only the entity itself and nearby road/grid data, with everything else going through
    // the lock points in LockPoints. Subclasses from mods and AIs whose methods are patched by mods
    // we have not checked fall back to the game's one-by-one simulation.
    internal static class SafetyPolicy
    {
        public static readonly Type[] VehicleAIs =
        {
            typeof(PassengerCarAI), typeof(CargoTruckAI), typeof(BusAI), typeof(TaxiAI), typeof(TrolleybusAI),
            typeof(AmbulanceAI), typeof(BankVanAI), typeof(FireTruckAI), typeof(GarbageTruckAI), typeof(HearseAI),
            typeof(MaintenanceTruckAI), typeof(ParkMaintenanceVehicleAI), typeof(PoliceCarAI), typeof(PostVanAI),
            typeof(SnowTruckAI), typeof(WaterTruckAI), typeof(DisasterResponseVehicleAI), typeof(BicycleAI),
            typeof(TramAI),
            // Trailers never lead; their leader simulates them, and only runs in parallel if they are listed.
            typeof(CarTrailerAI), typeof(TrolleybusTrailerAI),
        };

        public static readonly Type[] CitizenAIs =
        {
            typeof(ResidentAI), typeof(TouristAI), typeof(ServicePersonAI), typeof(FiremanAI),
            typeof(HearseDriverAI), typeof(ParamedicAI), typeof(PoliceOfficerAI), typeof(ParkWorkerAI),
            typeof(RescueWorkerAI),
        };

        // Mods whose patches on these hot paths were reviewed: they only read shared data, touch data of
        // the entity's own road segment, or swap buffer and map-size constants (MoreCitizenUnits, EightyOne2).
        private static readonly string[] TrustedAssemblies = { "NodeControllerRenewal", "MoreVehicles", "MoreCitizenUnits", "EightyOne2" };

        // TM:PE internals change between releases; only the reviewed release is trusted.
        private static readonly Version TmpeAudited = new Version(11, 9, 4);

        // Marks reasons that only note a patch the user chose to trust; everything else kept something one-by-one.
        public const string TrustedBySetting = "trusted by setting: ";

        private static volatile Snapshot s_current = Snapshot.Empty;

        public static Snapshot Current => s_current;

        public sealed class Snapshot
        {
            public static readonly Snapshot Empty = new Snapshot(new HashSet<Type>(), new HashSet<Type>(), false, new List<string>(), 0);

            public readonly HashSet<Type> VehicleAIs;
            public readonly HashSet<Type> CitizenAIs;
            public readonly bool Immaterial;
            public readonly List<string> Reasons;
            public readonly int Version;

            public Snapshot(HashSet<Type> vehicles, HashSet<Type> citizens, bool immaterial, List<string> reasons, int version)
            {
                VehicleAIs = vehicles;
                CitizenAIs = citizens;
                Immaterial = immaterial;
                Reasons = reasons;
                Version = version;
            }
        }

        private static int s_version;
        private static string s_lastSignature;

        // Runs on the main thread; the simulation thread only reads the published snapshot.
        public static void Evaluate()
        {
            var vehicles = new HashSet<Type>(VehicleAIs);
            var citizens = new HashSet<Type>(CitizenAIs);
            bool immaterial = true;
            var reasons = new List<string>();
            bool trustAll = Settings.Current.TrustUnknownPatches;

            foreach (var method in Harmony.GetAllPatchedMethods().ToList())
            {
                var declaring = method.DeclaringType;
                if (declaring == null || LockPoints.IsLockPoint(method) || Patcher.IsOwnTarget(method)) continue;

                string key = declaring.Name + "::" + method.Name;
                bool vehicleRelevant = HotMethods.Vehicle.Contains(key);
                bool citizenRelevant = HotMethods.Citizen.Contains(key);
                bool immaterialRelevant = HotMethods.Immaterial.Contains(key);
                if (!vehicleRelevant && !citizenRelevant && !immaterialRelevant) continue;

                var info = Harmony.GetPatchInfo(method);
                if (info == null) continue;
                var untrusted = info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                    .Select(p => p.PatchMethod.DeclaringType?.Assembly)
                    .Where(a => a != null && !IsTrusted(a))
                    .Select(a => a.GetName().Name)
                    .Distinct()
                    .ToList();
                if (untrusted.Count == 0) continue;
                if (trustAll)
                {
                    reasons.Add($"{TrustedBySetting}{declaring.Name}.{method.Name} patched by {string.Join(", ", untrusted.ToArray())}");
                    continue;
                }

                string reason = $"{declaring.Name}.{method.Name} is patched by {string.Join(", ", untrusted.ToArray())}";
                if (vehicleRelevant) Exclude(vehicles, declaring, reason, reasons);
                if (citizenRelevant) Exclude(citizens, declaring, reason, reasons);
                if (immaterialRelevant && immaterial)
                {
                    immaterial = false;
                    reasons.Add($"{reason} -> land value and coverage one-by-one");
                }
            }

            string signature = string.Join("|", reasons.ToArray()) + "#" + vehicles.Count + "#" + citizens.Count + "#" + immaterial;
            if (signature == s_lastSignature) return;
            s_lastSignature = signature;
            s_current = new Snapshot(vehicles, citizens, immaterial, reasons, ++s_version);
            Log.Info($"Parallel-safe AI types: {vehicles.Count}/{VehicleAIs.Length} vehicle, {citizens.Count}/{CitizenAIs.Length} citizen; land value and coverage {(immaterial ? "parallel" : "one-by-one")}");
            foreach (var r in reasons) Log.Info("  " + r);
        }

        private static void Exclude(HashSet<Type> set, Type declaring, string reason, List<string> reasons)
        {
            // A patch on a shared base type or struct affects every type in the stage.
            var hit = set.Where(t => t == declaring || t.IsSubclassOf(declaring)).ToList();
            if (hit.Count == 0) hit = set.ToList();
            foreach (var t in hit) set.Remove(t);
            if (hit.Count > 0) reasons.Add($"{reason} -> one-by-one: {string.Join(", ", hit.Select(t => t.Name).ToArray())}");
        }

        private static bool IsTrusted(Assembly assembly)
        {
            if (assembly == typeof(SafetyPolicy).Assembly) return true;
            var name = assembly.GetName();
            if (TrustedAssemblies.Contains(name.Name)) return true;
            if (name.Name == "TrafficManager")
                return name.Version.Major == TmpeAudited.Major && name.Version.Minor == TmpeAudited.Minor && name.Version.Build == TmpeAudited.Build;
            return false;
        }
    }
}
