using System;
using System.Reflection;
using System.Threading;
using ColossalFramework;
using ColossalFramework.Math;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Rendering
{
    // Replaces NetLane.RenderInstance, which draws the props and trees along roads, tracks and paths,
    // in the same way as BuildingRendering: the workers prepare the lanes drawn in the previous frame.
    internal static unsafe class RoadRendering
    {
        private const int ChunkSize = 16;

        // As in BuildingRendering, but a lane saves less than 1 us.
        private const int MinimumCount = 200;

        private delegate Vector3 PropPosition(ref Vector3 position, float t, uint laneId, NetInfo.Lane laneInfo, bool invert);

        private struct Entry
        {
            public uint Id;
            public ushort Segment;
            public bool Invert;
            public int LayerMask;
            public float StartAngle;
            public float EndAngle;
            public NetNode.FlagsLong StartFlags;
            public NetNode.FlagsLong EndFlags;
            public NetInfo.Lane Info;

            // Filled in by a worker in the next frame. No list: the game has to draw the lane.
            public ushort Flags;
            public float Length;
            public Vector3 From;
            public Vector3 To;
            public Scenery.ItemList List;
            public int Start;
            public int Count;
        }

        private static readonly MethodBase Target = AccessTools.DeclaredMethod(typeof(NetLane), nameof(NetLane.RenderInstance));

        // The lanes drawn in the previous frame, prepared for this one, and those drawn so far.
        private static Entry[] s_prepared;
        private static int s_preparedCount;
        private static Entry[] s_drawn;
        private static int s_drawnCount;

        // Per lane ID: where it was last put in s_drawn.
        private static int[] s_index;

        // Node Controller moves props sideways where it has changed a road's width or tilt.
        private static PropPosition s_nodeController;
        private static ushort s_checkedSegment;
        private static bool s_segmentChanged;

        private static NetLane[] s_lanes;
        private static NetSegment[] s_segments;
        private static int s_next;

        public static bool Available { get; private set; }

        public static void Patch(Harmony harmony) =>
            harmony.Patch(Target, prefix: new HarmonyMethod(typeof(RoadRendering), nameof(RenderLane)));

        // Runs when a city has loaded: every mod's prefabs are in place by then.
        public static void Prepare()
        {
            if (RenderStage.IsPatchedByOthers(Target, "NodeControllerRenewal") ||
                RenderStage.IsPatchedByOthers(AccessTools.DeclaredMethod(typeof(NetLaneProps.Prop), nameof(NetLaneProps.Prop.CheckFlags)))) return;

            s_nodeController = null;
            var patches = Harmony.GetPatchInfo(Target).Transpilers;
            if (patches.Count != 0)
            {
                var method = AccessTools.DeclaredMethod(patches[0].PatchMethod.DeclaringType, "FixPropPosition");
                if (method != null) s_nodeController = (PropPosition)Delegate.CreateDelegate(typeof(PropPosition), method, false);
                if (s_nodeController == null) return;
            }

            s_lanes = Singleton<NetManager>.instance.m_lanes.m_buffer;
            s_segments = Singleton<NetManager>.instance.m_segments.m_buffer;
            s_index = new int[s_lanes.Length];
            s_prepared = new Entry[2048];
            s_drawn = new Entry[2048];
            s_preparedCount = s_drawnCount = 0;
            Available = true;
        }

        public static void Release()
        {
            Available = false;
            s_prepared = null;
            s_drawn = null;
            s_index = null;
            s_lanes = null;
            s_segments = null;
            s_nodeController = null;
        }

        public static void Begin()
        {
            var drawn = s_drawn;
            s_drawn = s_prepared;
            s_prepared = drawn;
            s_preparedCount = s_drawnCount < MinimumCount ? 0 : s_drawnCount;
            s_drawnCount = 0;
            s_next = 0;
            s_checkedSegment = 0;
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
            var lane = s_lanes[entry.Id];
            entry.Start = list.Count;
            if (!AddProps(view, ref entry, ref lane, list))
            {
                list.Count = entry.Start;
                return;
            }
            entry.Flags = lane.m_flags;
            entry.Length = lane.m_length;
            entry.From = lane.m_bezier.a;
            entry.To = lane.m_bezier.d;
            entry.Count = list.Count - entry.Start;
            entry.List = list;
        }

        // The loop of NetLane.RenderInstance. False when a visible prop needs the game's own code.
        private static bool AddProps(View* view, ref Entry entry, ref NetLane lane, Scenery.ItemList list)
        {
            var info = entry.Info;
            var props = info.m_laneProps.m_props;
            int layerMask = entry.LayerMask;
            uint id = new InstanceID { NetSegment = entry.Segment }.RawData;
            var startFlags = entry.StartFlags;
            var endFlags = entry.EndFlags;
            bool backward = (info.m_finalDirection & NetInfo.Direction.Both) == NetInfo.Direction.Backward ||
                            (info.m_finalDirection & NetInfo.Direction.AvoidBoth) == NetInfo.Direction.AvoidForward;
            bool flip = backward != entry.Invert;
            if (backward)
            {
                startFlags = entry.EndFlags;
                endFlags = entry.StartFlags;
            }

            for (int i = 0; i < props.Length; i++)
            {
                var prop = props[i];
                if (lane.m_length < prop.m_minLength || !prop.CheckFlags((NetLane.Flags)lane.m_flags, startFlags, endFlags)) continue;
                int steps = 2;
                if (prop.m_repeatDistance > 1f) steps *= Mathf.Max(1, Mathf.RoundToInt(lane.m_length / prop.m_repeatDistance));
                float offset = prop.m_segmentOffset * 0.5f;
                if (lane.m_length != 0f) offset = Mathf.Clamp(offset + prop.m_position.z / lane.m_length, -0.5f, 0.5f);
                if (flip) offset = -offset;

                var propInfo = prop.m_finalProp;
                if ((object)propInfo != null && (layerMask & (1 << propInfo.m_prefabDataLayer)) != 0)
                {
                    var random = new Randomizer((int)entry.Id + i);
                    for (int step = 1; step <= steps; step += 2)
                    {
                        if (random.Int32(100u) >= prop.m_probability) continue;
                        float t = offset + step / (float)steps;
                        var variation = propInfo.GetVariation(ref random);
                        float scale = variation.m_minScale + random.Int32(10000u) * (variation.m_maxScale - variation.m_minScale) * 0.0001f;
                        int color = prop.m_colorMode == NetLaneProps.ColorMode.Default ? random.Int32(4u)
                            : prop.m_colorMode == NetLaneProps.ColorMode.EndState ? Scenery.EndColor : Scenery.StartColor;
                        var position = lane.m_bezier.Position(t);
                        position.y += prop.m_position.y;
                        if (!view->InRange(ref position, variation.m_maxRenderDistance)) continue;
                        var direction = lane.m_bezier.Tangent(t);
                        if (!(direction != Vector3.zero)) continue;
                        if (variation.m_requireWaterMap || variation.m_eventBillboard) return false;
                        // The game draws no lane props that need only a height map.
                        if (variation.m_requireHeightMap) continue;
                        if (flip) direction = -direction;
                        float angle = PlaceProp(ref entry, prop, t, ref direction, ref position) + prop.m_angle * ((float)Math.PI / 180f);
                        int before = list.Count;
                        Scenery.AddProp(view, list, variation, ref position, scale, angle, color, false, true, id);
                        if (list.Count != before) list.Items[before].AtEnd = t > 0.5f;
                    }
                }

                var treeInfo = prop.m_finalTree;
                if ((object)treeInfo == null) continue;
                if (prop.m_upgradable) treeInfo = s_segments[entry.Segment].TreeInfo ?? treeInfo;
                if ((layerMask & (1 << treeInfo.m_prefabDataLayer)) == 0) continue;
                var treeRandom = new Randomizer((int)entry.Id + i);
                bool disableRuined = prop.m_disableRuined && (s_segments[entry.Segment].m_flags & NetSegment.Flags.Flooded) == 0;
                for (int step = 1; step <= steps; step += 2)
                {
                    if (treeRandom.Int32(100u) >= prop.m_probability) continue;
                    float t = offset + step / (float)steps;
                    var variation = treeInfo.GetVariation(ref treeRandom);
                    float scale = variation.m_minRoadScale + treeRandom.Int32(10000u) * (variation.m_maxRoadScale - variation.m_minRoadScale) * 0.0001f;
                    float brightness = variation.m_minBrightness + treeRandom.Int32(10000u) * (variation.m_maxBrightness - variation.m_minBrightness) * 0.0001f;
                    var position = lane.m_bezier.Position(t);
                    position.y += prop.m_position.y;
                    if (prop.m_position.x != 0f)
                    {
                        var direction = lane.m_bezier.Tangent(t);
                        if (flip) direction = -direction;
                        MoveSideways(ref position, ref direction, prop.m_position.x);
                    }
                    Scenery.AddTree(view, list, variation, ref position, scale, brightness, false, disableRuined);
                }
            }
            return true;
        }

        private static void MoveSideways(ref Vector3 position, ref Vector3 direction, float distance)
        {
            direction.y = 0f;
            direction = Vector3.Normalize(direction);
            position.x += direction.z * distance;
            position.z -= direction.x * distance;
        }

        // Moves the prop to its side of the lane, following the angle of the road's ends, and returns its angle.
        private static float PlaceProp(ref Entry entry, NetLaneProps.Prop prop, float t, ref Vector3 direction, ref Vector3 position)
        {
            float sideways = prop.m_position.x;
            if (sideways != 0f) MoveSideways(ref position, ref direction, sideways);
            float angle = (float)Math.Atan2(direction.x, -direction.z);
            if (prop.m_cornerAngle == 0f && sideways == 0f) return angle;

            float turn = HalfTurn(entry.StartAngle + HalfTurn(entry.EndAngle - entry.StartAngle) * t - angle);
            if (turn != 0f && sideways != 0f)
            {
                float shift = (float)Math.Tan(turn) * sideways;
                position.x += direction.x * shift;
                position.z += direction.z * shift;
            }
            return angle + turn * prop.m_cornerAngle;
        }

        private static float HalfTurn(float angle)
        {
            if (angle > (float)Math.PI) angle -= (float)Math.PI * 2f;
            if (angle < -(float)Math.PI) angle += (float)Math.PI * 2f;
            return angle;
        }

        private static bool RenderLane(ref NetLane __instance, RenderManager.CameraInfo cameraInfo, ushort segmentID, uint laneID, NetInfo.Lane laneInfo,
            NetNode.FlagsLong startFlags, NetNode.FlagsLong endFlags, Color startColor, Color endColor, float startAngle, float endAngle, bool invert, int layerMask,
            Vector4 objectIndex1, Vector4 objectIndex2, int propIndex)
        {
            var laneProps = laneInfo.m_laneProps;
            if ((object)laneProps == null || laneProps.m_props == null || laneProps.m_props.Length == 0) return false;
            // Networks without a mesh of their own keep the props' heights elsewhere.
            if (!Available || propIndex != -1 || !RenderStage.Active) return true;
            if (s_nodeController != null && IsChangedByNodeController(segmentID, laneID, laneInfo, invert)) return true;

            ref var index = ref s_index[laneID];
            int previous = index;
            index = s_drawnCount;
            if (s_drawnCount == s_drawn.Length) Array.Resize(ref s_drawn, s_drawnCount * 2);
            ref var drawn = ref s_drawn[s_drawnCount++];
            drawn.Id = laneID;
            drawn.Segment = segmentID;
            drawn.Invert = invert;
            drawn.LayerMask = layerMask;
            drawn.StartAngle = startAngle;
            drawn.EndAngle = endAngle;
            drawn.StartFlags = startFlags;
            drawn.EndFlags = endFlags;
            drawn.Info = laneInfo;

            if (previous >= s_preparedCount || !RenderStage.Ready) return true;
            ref var prepared = ref s_prepared[previous];
            if (prepared.Id != laneID || prepared.List == null || prepared.Segment != segmentID || prepared.Invert != invert || prepared.LayerMask != layerMask ||
                prepared.StartAngle != startAngle || prepared.EndAngle != endAngle || prepared.StartFlags != startFlags || prepared.EndFlags != endFlags ||
                prepared.Info != laneInfo || prepared.Flags != __instance.m_flags || prepared.Length != __instance.m_length ||
                !Same(ref prepared.From, ref __instance.m_bezier.a) || !Same(ref prepared.To, ref __instance.m_bezier.d)) return true;

            var items = prepared.List.Items;
            for (int i = prepared.Start, end = prepared.Start + prepared.Count; i < end; i++)
            {
                ref var item = ref items[i];
                if ((object)item.Tree != null)
                {
                    Scenery.Draw(cameraInfo, ref item, RenderManager.DefaultColorLocation, default);
                    continue;
                }
                var color = item.ColorIndex == Scenery.StartColor ? startColor : item.ColorIndex == Scenery.EndColor ? endColor : Scenery.ColorOf(item.Prop, item.ColorIndex);
                var objectIndex = item.AtEnd ? objectIndex2 : objectIndex1;
                if (item.Kind == Scenery.Kind.PropGame)
                {
                    PropInstance.RenderInstance(cameraInfo, item.Prop, new InstanceID { RawData = item.Id }, item.Position, item.Scale, item.Angle, color, objectIndex, true);
                }
                else Scenery.Draw(cameraInfo, ref item, objectIndex, color);
            }
            return false;
        }

        private static bool Same(ref Vector3 a, ref Vector3 b) => a.x == b.x && a.y == b.y && a.z == b.z;

        private static bool IsChangedByNodeController(ushort segmentId, uint laneId, NetInfo.Lane laneInfo, bool invert)
        {
            if (segmentId == s_checkedSegment) return s_segmentChanged;
            s_checkedSegment = segmentId;
            var side = new Vector3(1f, 0f, 0f);
            return s_segmentChanged = s_nodeController(ref side, 0f, laneId, laneInfo, invert) != side || s_nodeController(ref side, 1f, laneId, laneInfo, invert) != side;
        }
    }
}
