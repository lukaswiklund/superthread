using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using ColossalFramework;
using ColossalFramework.Math;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Rendering
{
    // Replaces BuildingAI.RenderProps. The game goes through every prop and tree of every nearby
    // building each frame, picks its variation again and then mostly finds it too far away. Here the
    // workers do that for the buildings drawn in the previous frame. A building that has just come
    // into view, or has a prop that needs more, is drawn by the game's own code.
    internal static unsafe class BuildingRendering
    {
        private const int ChunkSize = 8;

        // Using the results means waiting for the workers earlier in the frame, which costs about
        // 0.13 ms. Each building saves about 3 us.
        private const int MinimumCount = 50;

        private struct Entry
        {
            public ushort Id;
            public ushort Instance;
            public bool Active;
            public int LayerMask;
            public BuildingInfo Info;

            // Filled in by a worker in the next frame. No list: the game has to draw the building.
            public Vector3 Origin;
            public float Cos;
            public Scenery.ItemList List;
            public int Start;
            public int Count;
        }

        private static readonly MethodBase Target = AccessTools.DeclaredMethod(typeof(BuildingAI), "RenderProps", new[]
        {
            typeof(RenderManager.CameraInfo), typeof(ushort), typeof(Building).MakeByRefType(), typeof(int),
            typeof(RenderManager.Instance).MakeByRefType(), typeof(bool), typeof(bool), typeof(bool),
        });

        // The buildings drawn in the previous frame, prepared for this one, and those drawn so far.
        private static Entry[] s_prepared;
        private static int s_preparedCount;
        private static Entry[] s_drawn;
        private static int s_drawnCount;

        // Per building ID: where it was last put in s_drawn.
        private static ushort[] s_index;

        // Per prefab index: whether the AI identifies its props the standard way.
        private static bool[] s_standard;

        private static RenderManager.Instance[] s_instances;
        private static ushort[] s_instanceIndices;
        private static int s_next;

        public static bool Available { get; private set; }

        public static void Patch(Harmony harmony) =>
            harmony.Patch(Target, prefix: new HarmonyMethod(typeof(BuildingRendering), nameof(RenderProps)));

        // Runs when a city has loaded: every mod's patches and prefabs are in place by then.
        public static void Prepare()
        {
            if (RenderStage.IsPatchedByOthers(Target)) return;

            int prefabs = PrefabCollection<BuildingInfo>.PrefabCount();
            s_standard = new bool[prefabs];
            var types = new Dictionary<Type, bool>();
            for (int i = 0; i < prefabs; i++)
            {
                var info = PrefabCollection<BuildingInfo>.GetPrefab((uint)i);
                if (info == null || info.m_buildingAI == null) continue;
                var type = info.m_buildingAI.GetType();
                if (!types.TryGetValue(type, out bool standard))
                {
                    types[type] = standard = type.GetMethod("GetPropRenderID", BindingFlags.Instance | BindingFlags.NonPublic).DeclaringType == typeof(BuildingAI);
                }
                s_standard[i] = standard && !info.m_isFloating;
            }

            s_index = new ushort[Singleton<BuildingManager>.instance.m_buildings.m_buffer.Length];
            s_prepared = new Entry[1024];
            s_drawn = new Entry[1024];
            s_preparedCount = s_drawnCount = 0;
            Available = true;
        }

        public static void Release()
        {
            Available = false;
            s_prepared = null;
            s_drawn = null;
            s_index = null;
            s_standard = null;
            s_instances = null;
            s_instanceIndices = null;
        }

        public static void Begin()
        {
            var drawn = s_drawn;
            s_drawn = s_prepared;
            s_prepared = drawn;
            s_preparedCount = s_drawnCount < MinimumCount ? 0 : s_drawnCount;
            s_drawnCount = 0;
            s_next = 0;
            var renderer = Singleton<RenderManager>.instance;
            s_instances = renderer.m_instances;
            s_instanceIndices = renderer.m_indices;
        }

        public static void Work(View* view, Scenery.ItemList list)
        {
            while (true)
            {
                int from = Interlocked.Add(ref s_next, ChunkSize) - ChunkSize;
                if (from >= s_preparedCount) return;
                int to = Math.Min(from + ChunkSize, s_preparedCount);
                for (int i = from; i < to; i++) Process(view, ref s_prepared[i], list);
            }
        }

        private static void Process(View* view, ref Entry entry, Scenery.ItemList list)
        {
            entry.List = null;
            var info = entry.Info;
            ref var instance = ref s_instances[entry.Instance];
            if (instance.m_holder != entry.Id || instance.m_dirty) return;
            var matrix = instance.m_dataMatrix1;
            entry.Start = list.Count;
            if ((entry.LayerMask & info.m_treeLayers) != 0 || view->InRange(ref instance.m_position, info.m_maxPropDistance + 72f))
            {
                fixed (RenderInstanceData* heights = &instance.m_extraData)
                {
                    if (!AddProps(view, ref entry, ref matrix, (ushort*)heights, list))
                    {
                        list.Count = entry.Start;
                        return;
                    }
                }
            }
            entry.Origin = new Vector3(matrix.m03, matrix.m13, matrix.m23);
            entry.Cos = matrix.m00;
            entry.Count = list.Count - entry.Start;
            entry.List = list;
        }

        // The loop of BuildingAI.RenderProps. False when a visible prop needs the game's own code.
        private static bool AddProps(View* view, ref Entry entry, ref Matrix4x4 matrix, ushort* heights, Scenery.ItemList list)
        {
            var info = entry.Info;
            var props = info.m_props;
            int layerMask = entry.LayerMask;
            ushort id = entry.Id;
            var buildings = Singleton<BuildingManager>.instance.m_buildings.m_buffer;
            ref var building = ref buildings[id];
            int length = building.Length;
            float angle = building.m_angle;

            var districts = Singleton<DistrictManager>.instance;
            ref var district = ref districts.m_districts.m_buffer[districts.GetDistrict(building.m_position)];
            ushort parent = Building.FindParentBuilding(id);
            byte parkId = districts.GetPark(buildings[parent != 0 ? parent : id].m_position);
            ref var park = ref districts.m_parks.m_buffer[parkId];
            bool campus = parkId != 0 && park.IsCampus && park.m_parkType != DistrictPark.ParkType.GenericCampus;

            for (int i = 0; i < props.Length; i++)
            {
                var prop = props[i];
                var random = new Randomizer((id << 6) | prop.m_index);
                if (random.Int32(100u) >= prop.m_probability || length < prop.m_requiredLength) continue;

                var propInfo = prop.m_finalProp;
                var treeInfo = prop.m_finalTree;
                bool onTerrain = !prop.m_fixedHeight || info.m_requireHeightMap;
                if ((object)propInfo != null)
                {
                    propInfo = Scenery.Variation(propInfo, ref random, ref district, ref park, campus);
                    if ((object)propInfo == null) return false;
                    float scale = propInfo.m_minScale + random.Int32(10000u) * (propInfo.m_maxScale - propInfo.m_minScale) * 0.0001f;
                    int color = random.Int32(4u);
                    if ((layerMask & (1 << propInfo.m_prefabDataLayer)) == 0 && !propInfo.m_hasEffects) continue;

                    Place(ref matrix, ref prop.m_position, onTerrain, heights, i, out var position);
                    if (!view->InRange(ref position, propInfo.m_maxRenderDistance)) continue;
                    if (Scenery.IsSpecial(propInfo)) return false;

                    bool dark = !prop.m_fixedHeight && (!info.m_colorizeEverything || propInfo.m_isDecal);
                    var instanceId = default(InstanceID);
                    if (info.m_randomEffectTiming) instanceId.SetBuildingProp(id, i);
                    else instanceId.Building = id;
                    Scenery.AddProp(view, list, propInfo, ref position, scale, angle + prop.m_radAngle, color, dark, entry.Active, instanceId.RawData);
                }
                else if ((object)treeInfo != null)
                {
                    treeInfo = treeInfo.GetVariation(ref random);
                    float scale = treeInfo.m_minScale + random.Int32(10000u) * (treeInfo.m_maxScale - treeInfo.m_minScale) * 0.0001f;
                    float brightness = treeInfo.m_minBrightness + random.Int32(10000u) * (treeInfo.m_maxBrightness - treeInfo.m_minBrightness) * 0.0001f;
                    if ((layerMask & (1 << treeInfo.m_prefabDataLayer)) == 0) continue;
                    Place(ref matrix, ref prop.m_position, onTerrain, heights, i, out var position);
                    Scenery.AddTree(view, list, treeInfo, ref position, scale, brightness, !info.m_colorizeEverything, false);
                }
            }
            return true;
        }

        private static void Place(ref Matrix4x4 m, ref Vector3 at, bool onTerrain, ushort* heights, int index, out Vector3 position)
        {
            position.x = m.m00 * at.x + m.m01 * at.y + m.m02 * at.z + m.m03;
            position.z = m.m20 * at.x + m.m21 * at.y + m.m22 * at.z + m.m23;
            if (!onTerrain) position.y = m.m10 * at.x + m.m11 * at.y + m.m12 * at.z + m.m13;
            // The game keeps the terrain height for a building's first 72 props and uses 0 for the rest.
            else position.y = index < 72 ? heights[index] * (1f / 64f) : 0f;
        }

        private static bool RenderProps(BuildingAI __instance, RenderManager.CameraInfo cameraInfo, ushort buildingID, ref Building data, int layerMask,
            ref RenderManager.Instance instance, bool renderFixed, bool renderNonfixed, bool isActive)
        {
            if (!Available || !renderFixed || !renderNonfixed || !RenderStage.Active) return true;
            var info = __instance.m_info;
            if (info.m_props == null || ((layerMask & info.m_treeLayers) == 0 && !cameraInfo.CheckRenderDistance(instance.m_position, info.m_maxPropDistance + 72f))) return false;
            if ((uint)info.m_prefabDataIndex >= (uint)s_standard.Length || !s_standard[info.m_prefabDataIndex]) return true;

            ref var index = ref s_index[buildingID];
            int previous = index;
            index = (ushort)s_drawnCount;
            if (s_drawnCount == s_drawn.Length) Array.Resize(ref s_drawn, s_drawnCount * 2);
            ref var drawn = ref s_drawn[s_drawnCount++];
            drawn.Id = buildingID;
            drawn.Instance = s_instanceIndices[buildingID];
            drawn.Active = isActive;
            drawn.LayerMask = layerMask;
            drawn.Info = info;

            if (previous >= s_preparedCount || !RenderStage.Ready) return true;
            ref var prepared = ref s_prepared[previous];
            if (prepared.Id != buildingID || prepared.List == null || prepared.LayerMask != layerMask || prepared.Active != isActive || (object)prepared.Info != info) return true;
            ref var matrix = ref instance.m_dataMatrix1;
            if (prepared.Origin.x != matrix.m03 || prepared.Origin.y != matrix.m13 || prepared.Origin.z != matrix.m23 || prepared.Cos != matrix.m00) return true;

            var items = prepared.List.Items;
            for (int i = prepared.Start, end = prepared.Start + prepared.Count; i < end; i++)
            {
                ref var item = ref items[i];
                var color = (object)item.Prop != null ? Scenery.ColorOf(item.Prop, item.ColorIndex) : default;
                if (item.Kind != Scenery.Kind.PropGame && item.Kind != Scenery.Kind.PropGameOnTerrain)
                {
                    Scenery.Draw(cameraInfo, ref item, instance.m_dataVector3, color);
                    continue;
                }
                var objectIndex = instance.m_dataVector3;
                if (!item.KeepLight) objectIndex.z = 0f;
                var id = new InstanceID { RawData = item.Id };
                if (item.Kind == Scenery.Kind.PropGame)
                {
                    PropInstance.RenderInstance(cameraInfo, item.Prop, id, item.Position, item.Scale, item.Angle, color, objectIndex, isActive);
                }
                else
                {
                    PropInstance.RenderInstance(cameraInfo, item.Prop, id, item.Position, item.Scale, item.Angle, color, objectIndex, isActive,
                        instance.m_dataTexture0, instance.m_dataVector1, instance.m_dataVector2);
                }
            }
            return false;
        }
    }
}
