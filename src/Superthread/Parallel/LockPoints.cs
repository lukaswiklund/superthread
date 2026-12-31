using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Superthread.Threading;
using HarmonyLib;

namespace Superthread.Parallel
{
    // Methods that reach beyond the entity being simulated. On a worker thread each of them runs
    // under WorldLock, so they execute one at a time exactly as they would on the simulation thread.
    //
    // The list comes from walking the call graph of every AI in SafetyPolicy (plus TM:PE 11.9.4's
    // patches on them) and stopping at the first call that creates or releases objects, edits linked
    // lists owned by buildings, citizens or transport lines, posts transfer offers or moves money.
    // What stays unlocked writes only the entity's own data and data of the road it is on, which the
    // tile scheduler keeps away from other threads.
    internal static class LockPoints
    {
        // Matched by name on every AI class (vanilla and modded) that declares them.
        private static readonly string[] AiMethodNames =
        {
            "ArriveAtTarget", "ArriveAtSource", "ArriveAtDestination", "SetTarget", "SetSource",
            "StartPathFind", "PathfindSuccess", "PathfindFailure", "TrySpawn", "Spawn", "Unspawn", "InvalidPath",
            "LoadPassengers", "UnloadPassengers", "RemoveTarget", "RemoveSource", "ParkVehicle", "ReleaseVehicle",
            "BuildingDeactivated", "ChangeVehicleType", "EnterVehicle", "TransportArriveAtSource",
            "TransportArriveAtTarget", "SetTransportLine", "CanLeave", "StartMoving", "AddWind", "EnterParkArea",
            "EnterTollRoad", "SpawnVehicle", "SpawnBicycle", "ExtinguishFire", "TryCollectMail", "TryCollectCrime",
            "TryCollectSnow", "TryCollectWater", "TryCollectGarbage", "CheckBuilding", "HandleWaterSource",
            "ModifyMaterialBuffer", "CollapseBuilding", "CollapseSegment", "BurnBuilding", "ManualActivation",
            "TryJoinVehicle", "EnterBuildingSegment", "ArrestCriminals", "UnloadCriminals", "CreateFireman",
            "CreatePolice", "CreateWorker", "CreateParamedic", "SpawnPrisoner", "TryMaintainRoad", "TryMaintainPark",
            "DeactivateDisaster", "BuildingUpgraded", "StartUpgrading",
        };

        private static readonly Dictionary<Type, string[]> GameMethods = new Dictionary<Type, string[]>
        {
            { typeof(VehicleManager), new[] { "CreateVehicle", "ReleaseVehicle", "CreateParkedVehicle", "ReleaseParkedVehicle" } },
            { typeof(CitizenManager), new[] { "CreateCitizen", "ReleaseCitizen", "CreateCitizenInstance", "ReleaseCitizenInstance", "CreateUnits", "ReleaseUnits" } },
            { typeof(TransferManager), new[] { "AddIncomingOffer", "AddOutgoingOffer", "RemoveIncomingOffer", "RemoveOutgoingOffer" } },
            { typeof(EconomyManager), new[] { "AddResource", "FetchResource", "AddPrivateIncome" } },
            { typeof(BuildingManager), new[] { "UpdateFlags", "UpdateNotifications", "UpdateBuildingColors", "UpdateBuildingRenderer", "UpdateParkingSpaces", "ReleaseBuilding", "UpdateBuilding" } },
            { typeof(NetManager), new[] { "ReleaseSegment", "ReleaseNode", "UpdateSegment", "UpdateNode", "UpdateSegmentColors", "UpdateNodeColors", "UpdateSegmentNotifications", "UpdateNodeNotifications", "UpdateSegmentRenderer", "UpdateNodeRenderer", "AddSmoothColor" } },
            { typeof(DisasterManager), new[] { "UnDetectDisaster", "DetectDisaster" } },
            { typeof(PropManager), new[] { "ReleaseProp" } },
            { typeof(TreeManager), new[] { "ReleaseTree", "BurnTree" } },
            { typeof(NaturalResourceManager), new[] { "AreaModifiedB", "AreaModified" } },
            { typeof(MessageManager), new[] { "TryCreateMessage", "QueueMessage" } },
            { typeof(GuideManager), new[] { "Activate", "Deactivate" } },
            { typeof(Vehicle), new[] { "Spawn", "Unspawn", "CreateTrailer" } },
            { typeof(CitizenInstance), new[] { "Spawn", "Unspawn" } },
            { typeof(Citizen), new[] { "SetVehicle", "SetParkedVehicle", "SetVisitplace", "SetWorkplace", "SetHome", "SetStudentplace", "SetHotel", "ResetHotel" } },
            // The immaterial resource cell update adds every cell's land value to its district.
            { typeof(District), new[] { "AddGroundData" } },
            { typeof(Building), new[] { "AddGuestVehicle", "RemoveGuestVehicle", "AddOwnVehicle", "RemoveOwnVehicle", "AddSourceCitizen", "RemoveSourceCitizen", "AddTargetCitizen", "RemoveTargetCitizen" } },
            { typeof(TransportLine), new[] { "LeaveStop", "AddVehicle", "RemoveVehicle" } },
        };

        // TM:PE 11.9.4 calls these from its vehicle and pedestrian step patches; they edit parked cars,
        // citizens and buildings far from the caller. Resolved by name so TM:PE stays optional.
        private static readonly Dictionary<string, string[]> TmpeMethods = new Dictionary<string, string[]>
        {
            { "TrafficManager.Manager.Impl.AdvancedParkingManager", new[] { "CitizenApproachingParkedCarSimulationStep", "CitizenApproachingTargetSimulationStep", "UpdateCarPathState", "UpdateCitizenPathState", "TryMoveParkedVehicle", "SwapParkedVehicleWithElectric" } },
            { "TrafficManager.Manager.Impl.ExtVehicleManager", new[] { "OnSpawnVehicle", "OnDespawnVehicle", "OnStartPathFind", "OnCreateVehicle", "OnReleaseVehicle" } },
        };

        private static readonly HashSet<MethodBase> s_methods = new HashSet<MethodBase>();

        // Null until CollectTmpe finds TM:PE.
        public static Assembly LockedTmpe { get; private set; }

        public static bool IsLockPoint(MethodBase method) => s_methods.Contains(method);

        public static List<MethodBase> Collect()
        {
            s_methods.Clear();
            LockedTmpe = null;
            var names = new HashSet<string>(AiMethodNames);

            foreach (var type in AllTypes())
            {
                if (type.IsGenericTypeDefinition || !typeof(PrefabAI).IsAssignableFrom(type)) continue;
                foreach (var m in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                    if (names.Contains(m.Name) && Patchable(m)) s_methods.Add(m);
            }

            foreach (var entry in GameMethods)
                AddDeclared(entry.Key, entry.Value);

            return s_methods.ToList();
        }

        public static List<MethodBase> CollectTmpe()
        {
            var game = new HashSet<MethodBase>(s_methods);
            foreach (var entry in TmpeMethods)
            {
                var type = AccessTools.TypeByName(entry.Key);
                if (type == null) continue;
                AddDeclared(type, entry.Value);
                LockedTmpe = type.Assembly;
            }
            return s_methods.Where(m => !game.Contains(m)).ToList();
        }

        private static void AddDeclared(Type type, string[] names)
        {
            foreach (var m in type.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                if (names.Contains(m.Name) && Patchable(m)) s_methods.Add(m);
        }

        private static bool Patchable(MethodInfo m) =>
            !m.IsAbstract && !m.IsGenericMethodDefinition && m.GetMethodBody() != null;

        private static IEnumerable<Type> AllTypes()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = e.Types.Where(t => t != null).ToArray();
                }
                catch
                {
                    continue;
                }
                foreach (var t in types) yield return t;
            }
        }

        [HarmonyPriority(Priority.First)]
        public static void Prefix(out bool __state) => __state = WorldLock.EnterIfParallel();

        [HarmonyPriority(Priority.Last)]
        public static void Finalizer(bool __state)
        {
            if (__state) WorldLock.Exit();
        }
    }
}
