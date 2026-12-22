using System;
using System.Collections.Generic;
using System.Threading;
using ColossalFramework;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Rendering
{
    // Replaces Vehicle.RenderInstance inside the vehicle manager's render loop. The workers do the
    // culling and the interpolation for every vehicle; the main thread only hands the visible ones to
    // the game's batches. Vehicles that need more than that still go through the game's own code.
    internal static unsafe class VehicleRendering
    {
        private const int ChunkSize = 256;

        private enum Kind : byte
        {
            NotSpawned,
            Hidden,
            Game,
            Near,
            Lod,
            LodWithEffects,
        }

        private struct Entry
        {
            public Kind Kind;
            public bool Underground;
            public bool Overground;
            public ushort InfoIndex;
            public float Blink;
            public float Acceleration;
            public Vector3 Position;
            public Vector3 Sway;
            public Vector3 Velocity;
            public Quaternion Rotation;
            public Vector4 Light;
            public Vector4 Tyre;
            public Matrix4x4 Body;
        }

        private struct LinearColor
        {
            public Color Source;
            public Vector4 Linear;
        }

        private struct View
        {
            public Vector3 Position;
            public Vector3 Forward;
            public Vector3 Min;
            public Vector3 Max;
            public Vector3 ShadowOffset;
            public float Height;
            public float MinRenderDistance;
            public float ReferenceTimer;
            public float DayLight;
            public int LayerMask;
            public int UndergroundMask;
            public bool Effects;

            // Normal and distance of the six sides of what the camera sees.
            public fixed float Planes[24];
        }

        private static readonly Type[] BodyMatrixArguments =
        {
            typeof(Vehicle.Flags), typeof(Vector3).MakeByRefType(), typeof(Quaternion).MakeByRefType(),
            typeof(Vector3).MakeByRefType(), typeof(Vector3).MakeByRefType(),
        };

        private static int s_callSites;
        private static bool s_effectsPatched;
        private static bool s_ready;

        // Effect types without rendering code of their own, such as engine sounds.
        private static HashSet<Type> s_silentEffects;

        private static Entry[] s_entries;
        private static LinearColor[] s_colors;

        // Per prefab index: the AI when it draws the plain way (no overrides), otherwise null.
        private static VehicleAI[] s_plainAIs;

        private static Vehicle[] s_vehicles;
        private static View s_view;
        private static int s_next;

        public static readonly Action Work = ProcessChunks;

        public static bool Available { get; private set; }

        public static void Patch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(VehicleManager), "EndRenderingImpl"),
                prefix: new HarmonyMethod(typeof(VehicleRendering), nameof(BeforeLoop)),
                postfix: new HarmonyMethod(typeof(VehicleRendering), nameof(AfterLoop)),
                transpiler: new HarmonyMethod(typeof(VehicleRendering), nameof(LoopTranspiler)));
            if (s_callSites != 1) Log.Warning($"Unexpected vehicle render loop shape: {s_callSites} call sites rewritten");
        }

        private static IEnumerable<CodeInstruction> LoopTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var target = AccessTools.Method(typeof(Vehicle), nameof(Vehicle.RenderInstance), new[] { typeof(RenderManager.CameraInfo), typeof(ushort) });
            return Patcher.Redirect(instructions, m => m == target, AccessTools.Method(typeof(VehicleRendering), nameof(Render)), out s_callSites);
        }

        // Runs when a city has loaded: every mod's patches and prefabs are in place by then.
        public static void Prepare()
        {
            if (s_callSites != 1) return;
            foreach (var method in AccessTools.GetDeclaredMethods(typeof(Vehicle)))
                if (method.Name == nameof(Vehicle.RenderInstance) && RenderStage.IsPatchedByOthers(method)) return;
            if (RenderStage.IsPatchedByOthers(AccessTools.DeclaredMethod(typeof(VehicleAI), nameof(VehicleAI.CalculateBodyMatrix), BodyMatrixArguments))) return;

            s_effectsPatched = false;
            foreach (var type in new[] { typeof(LightEffect), typeof(ParticleEffect), typeof(MultiEffect), typeof(EffectInfo) })
                s_effectsPatched |= RenderStage.IsPatchedByOthers(AccessTools.DeclaredMethod(type, nameof(EffectInfo.RenderEffect)));

            int prefabs = PrefabCollection<VehicleInfo>.PrefabCount();
            s_plainAIs = new VehicleAI[prefabs];
            s_silentEffects = new HashSet<Type>();
            var plainTypes = new Dictionary<Type, bool>();
            for (int i = 0; i < prefabs; i++)
            {
                var info = PrefabCollection<VehicleInfo>.GetPrefab((uint)i);
                if (info == null || info.m_vehicleAI == null || info.m_generatedInfo == null || info.m_lodTransforms == null) continue;
                var type = info.m_vehicleAI.GetType();
                if (!plainTypes.TryGetValue(type, out bool plain)) plainTypes[type] = plain = DrawsThePlainWay(type);
                if (!plain) continue;
                s_plainAIs[i] = info.m_vehicleAI;
                if (info.m_effects == null) continue;
                foreach (var effect in info.m_effects) FindSilentEffects(effect.m_effect);
            }

            int capacity = Singleton<VehicleManager>.instance.m_vehicles.m_buffer.Length;
            s_entries = new Entry[capacity];
            s_colors = new LinearColor[capacity];
            Available = true;
        }

        public static void Release()
        {
            Available = false;
            s_entries = null;
            s_colors = null;
            s_plainAIs = null;
            s_vehicles = null;
        }

        private static void FindSilentEffects(EffectInfo effect)
        {
            if (effect == null) return;
            if (effect is MultiEffect multi && multi.m_effects != null)
                foreach (var part in multi.m_effects) FindSilentEffects(part.m_effect);
            else if (effect.GetType().GetMethod(nameof(EffectInfo.RenderEffect)).DeclaringType == typeof(EffectInfo)) s_silentEffects.Add(effect.GetType());
        }

        private static bool DrawsThePlainWay(Type type)
        {
            return type.GetMethod(nameof(VehicleAI.CalculateBodyMatrix), BodyMatrixArguments).DeclaringType == typeof(VehicleAI) &&
                   type.GetMethod(nameof(VehicleAI.RenderExtraStuff)).DeclaringType == typeof(VehicleAI) &&
                   type.GetMethod(nameof(VehicleAI.GetEffectMeshData)).DeclaringType == typeof(VehicleAI);
        }

        public static bool Begin(RenderManager.CameraInfo camera)
        {
            var vehicles = Singleton<VehicleManager>.instance;
            s_vehicles = vehicles.m_vehicles.m_buffer;
            if (s_vehicles.Length != s_entries.Length) return false;

            var shadow = camera.m_shadowOffset;
            var view = new View
            {
                Position = camera.m_position,
                Forward = camera.m_forward,
                Min = camera.m_bounds.min,
                Max = camera.m_bounds.max,
                ShadowOffset = shadow,
                Height = camera.m_height,
                MinRenderDistance = RenderManager.LevelOfDetailFactor * 5000f,
                ReferenceTimer = Singleton<SimulationManager>.instance.m_referenceTimer,
                DayLight = Singleton<RenderManager>.instance.lightSystem.DayLightIntensity,
                LayerMask = camera.m_layerMask,
                UndergroundMask = 1 << vehicles.m_undergroundLayer,
                Effects = Singleton<InfoManager>.instance.CurrentMode == InfoManager.InfoMode.None,
            };
            SetPlane(view.Planes, camera.m_planeA);
            SetPlane(view.Planes + 4, camera.m_planeB);
            SetPlane(view.Planes + 8, camera.m_planeC);
            SetPlane(view.Planes + 12, camera.m_planeD);
            SetPlane(view.Planes + 16, camera.m_planeE);
            SetPlane(view.Planes + 20, camera.m_planeF);
            s_view = view;
            s_next = 0;
            return true;
        }

        private static void SetPlane(float* target, Plane plane)
        {
            var normal = plane.normal;
            target[0] = normal.x;
            target[1] = normal.y;
            target[2] = normal.z;
            target[3] = plane.distance;
        }

        private static void ProcessChunks()
        {
            var view = s_view;
            var vehicles = s_vehicles;
            fixed (Vehicle* vehicle = vehicles)
            fixed (Entry* entry = s_entries)
            {
                while (true)
                {
                    int from = Interlocked.Add(ref s_next, ChunkSize) - ChunkSize;
                    if (from >= vehicles.Length) return;
                    int to = Math.Min(from + ChunkSize, vehicles.Length);
                    for (int id = from; id < to; id++)
                    {
                        entry[id].Kind = (vehicle[id].m_flags & Vehicle.Flags.Spawned) == 0
                            ? Kind.NotSpawned
                            : Process(&view, vehicle + id, entry + id, (ushort)id);
                    }
                }
            }
        }

        private static Kind Process(View* view, Vehicle* vehicle, Entry* entry, ushort id)
        {
            int infoIndex = vehicle->m_infoIndex;
            if (infoIndex >= s_plainAIs.Length) return Kind.Game;
            var ai = s_plainAIs[infoIndex];
            if ((object)ai == null) return Kind.Game;
            var info = ai.m_info;
            if ((object)info.m_vehicleAI != ai) return Kind.Game;

            uint frame = vehicle->GetTargetFrame(info, id);
            var from = FrameAt(vehicle, frame - 32);

            float maxDistance = Math.Min(Math.Max(info.m_maxRenderDistance, view->MinRenderDistance),
                info.m_maxRenderDistance * (1f + view->Height * 0.0005f) + view->Height * 0.4f);
            if (!InRange(view, ref from->m_position, maxDistance) ||
                !Intersects(view, ref from->m_position, info.m_generatedInfo.m_size.z * 0.5f + 15f)) return Kind.Hidden;

            var to = FrameAt(vehicle, frame - 16);
            bool underground = to->m_underground && from->m_underground;
            bool transition = to->m_transition || from->m_transition;
            if (to->m_insideBuilding && from->m_insideBuilding && !transition) return Kind.Hidden;
            bool layerVisible = (view->LayerMask & (1 << info.m_prefabDataLayer)) != 0;
            if (underground && !transition)
            {
                if ((view->LayerMask & view->UndergroundMask) == 0) return Kind.Hidden;
                if (!layerVisible) return Kind.Game;
            }
            else if (!layerVisible) return Kind.Hidden;

            // Racing vehicles follow a spline that only the game's code knows.
            if (vehicle->m_custom != 0 && info.m_class.m_service == ItemClass.Service.Race) return Kind.Game;

            float t = ((frame & 0xF) + view->ReferenceTimer) * 0.0625f;
            Interpolate(ref from->m_position, ref from->m_velocity, ref to->m_position, ref to->m_velocity, t, out entry->Position);
            Interpolate(ref from->m_swayPosition, ref from->m_swayVelocity, ref to->m_swayPosition, ref to->m_swayVelocity, t, out entry->Sway);
            entry->Sway.x *= info.m_leanMultiplier / Math.Max(1f, info.m_generatedInfo.m_wheelGauge);
            entry->Sway.z *= info.m_nodMultiplier / Math.Max(1f, info.m_generatedInfo.m_wheelBase);
            Lerp(ref from->m_rotation, ref to->m_rotation, t, out entry->Rotation);
            entry->Light = t >= 0.5f ? to->m_lightIntensity : from->m_lightIntensity;
            entry->Blink = t >= 0.5f ? to->m_blinkState : from->m_blinkState;
            entry->Tyre.x = from->m_steerAngle + (to->m_steerAngle - from->m_steerAngle) * t;
            entry->Tyre.y = from->m_travelDistance + (to->m_travelDistance - from->m_travelDistance) * t;
            entry->Velocity.x = (from->m_velocity.x + (to->m_velocity.x - from->m_velocity.x) * t) * 3.75f;
            entry->Velocity.y = (from->m_velocity.y + (to->m_velocity.y - from->m_velocity.y) * t) * 3.75f;
            entry->Velocity.z = (from->m_velocity.z + (to->m_velocity.z - from->m_velocity.z) * t) * 3.75f;
            entry->Acceleration = Length(ref to->m_velocity) - Length(ref from->m_velocity);
            entry->Underground = underground || transition;
            entry->Overground = !underground || transition;
            entry->InfoIndex = (ushort)infoIndex;

            if (InRange(view, ref entry->Position, info.m_lodRenderDistance)) return Kind.Near;

            var flags = vehicle->m_flags;
            BodyMatrix(entry, (flags & Vehicle.Flags.Inverted) != 0);
            return view->Effects && AnyEffectVisible(view, info, entry, flags, vehicle->m_flags2) ? Kind.LodWithEffects : Kind.Lod;
        }

        private static Vehicle.Frame* FrameAt(Vehicle* vehicle, uint frame)
        {
            switch ((frame >> 4) & 3)
            {
                case 0: return &vehicle->m_frame0;
                case 1: return &vehicle->m_frame1;
                case 2: return &vehicle->m_frame2;
                default: return &vehicle->m_frame3;
            }
        }

        // CameraInfo.CheckRenderDistance
        private static bool InRange(View* view, ref Vector3 point, float maxDistance)
        {
            float ahead = maxDistance * 0.45f;
            float x = point.x - view->Position.x - view->Forward.x * ahead;
            float y = point.y - view->Position.y - view->Forward.y * ahead;
            float z = point.z - view->Position.z - view->Forward.z * ahead;
            return x * x + y * y + z * z < maxDistance * maxDistance * 0.3025f;
        }

        // CameraInfo.Intersect
        private static bool Intersects(View* view, ref Vector3 point, float radius)
        {
            var low = new Vector3(point.x - radius, point.y - radius, point.z - radius);
            var high = new Vector3(point.x + radius, point.y + radius, point.z + radius);
            if (view->ShadowOffset.x > 0f) high.x += view->ShadowOffset.x;
            else low.x += view->ShadowOffset.x;
            if (view->ShadowOffset.y > 0f) high.y += view->ShadowOffset.y;
            else low.y += view->ShadowOffset.y;
            if (view->ShadowOffset.z > 0f) high.z += view->ShadowOffset.z;
            else low.z += view->ShadowOffset.z;
            if (low.x > view->Max.x || high.x < view->Min.x || low.y > view->Max.y || high.y < view->Min.y ||
                low.z > view->Max.z || high.z < view->Min.z) return false;

            for (float* plane = view->Planes; plane < view->Planes + 24; plane += 4)
            {
                if (plane[3] + plane[0] * (plane[0] < 0f ? low.x : high.x) + plane[1] * (plane[1] < 0f ? low.y : high.y) +
                    plane[2] * (plane[2] < 0f ? low.z : high.z) < 0f) return false;
            }
            return true;
        }

        private static void Interpolate(ref Vector3 p0, ref Vector3 v0, ref Vector3 p1, ref Vector3 v1, float t, out Vector3 result)
        {
            float s = 1f - t;
            float a = s * s * s, b = 3f * t * s * s, c = 3f * t * t * s, d = t * t * t;
            float ab = a + b, cd = c + d;
            b *= 0.333f;
            c *= 0.333f;
            result.x = p0.x * ab + v0.x * b + p1.x * cd - v1.x * c;
            result.y = p0.y * ab + v0.y * b + p1.y * cd - v1.y * c;
            result.z = p0.z * ab + v0.z * b + p1.z * cd - v1.z * c;
        }

        // Quaternion.Lerp
        private static void Lerp(ref Quaternion a, ref Quaternion b, float t, out Quaternion result)
        {
            float s = 1f - t;
            if (a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w < 0f) t = -t;
            float x = a.x * s + b.x * t, y = a.y * s + b.y * t, z = a.z * s + b.z * t, w = a.w * s + b.w * t;
            float length = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
            float scale = length > 0f ? 1f / length : 0f;
            result.x = x * scale;
            result.y = y * scale;
            result.z = z * scale;
            result.w = length > 0f ? w * scale : 1f;
        }

        private static float Length(ref Vector3 v) => (float)Math.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);

        // VehicleAI.CalculateBodyMatrix: position, rotation * Euler(sway.z, 0, -sway.x), and the
        // inverted vehicle's (-1, 1, -1) scale.
        private static void BodyMatrix(Entry* entry, bool inverted)
        {
            var q = entry->Rotation;
            var sway = entry->Sway;
            if (sway.x != 0f || sway.z != 0f)
            {
                float sx = (float)Math.Sin(sway.z * 0.5f), cx = (float)Math.Cos(sway.z * 0.5f);
                float sz = (float)Math.Sin(sway.x * -0.5f), cz = (float)Math.Cos(sway.x * -0.5f);
                float ex = sx * cz, ey = -sx * sz, ez = cx * sz, ew = cx * cz;
                float x = q.w * ex + q.x * ew + q.y * ez - q.z * ey;
                float y = q.w * ey + q.y * ew + q.z * ex - q.x * ez;
                float z = q.w * ez + q.z * ew + q.x * ey - q.y * ex;
                float w = q.w * ew - q.x * ex - q.y * ey - q.z * ez;
                q.x = x;
                q.y = y;
                q.z = z;
                q.w = w;
            }

            float x2 = q.x + q.x, y2 = q.y + q.y, z2 = q.z + q.z;
            float xx = q.x * x2, yy = q.y * y2, zz = q.z * z2, xy = q.x * y2, xz = q.x * z2, yz = q.y * z2;
            float wx = q.w * x2, wy = q.w * y2, wz = q.w * z2;
            float side = inverted ? -1f : 1f;
            Matrix4x4* body = &entry->Body;
            body->m00 = (1f - (yy + zz)) * side;
            body->m10 = (xy + wz) * side;
            body->m20 = (xz - wy) * side;
            body->m30 = 0f;
            body->m01 = xy - wz;
            body->m11 = 1f - (xx + zz);
            body->m21 = yz + wx;
            body->m31 = 0f;
            body->m02 = (xz + wy) * side;
            body->m12 = (yz - wx) * side;
            body->m22 = (1f - (xx + yy)) * side;
            body->m32 = 0f;
            body->m03 = entry->Position.x;
            body->m13 = entry->Position.y + sway.y;
            body->m23 = entry->Position.z;
            body->m33 = 1f;
        }

        private static bool AnyEffectVisible(View* view, VehicleInfo info, Entry* entry, Vehicle.Flags flags, Vehicle.Flags2 flags2)
        {
            var effects = info.m_effects;
            if (effects == null) return false;
            for (int i = 0; i < effects.Length; i++)
            {
                if (IsActive(ref effects[i], flags, flags2) && CanBeVisible(view, effects[i].m_effect, info, &entry->Body)) return true;
            }
            return false;
        }

        private static bool IsActive(ref VehicleInfo.Effect effect, Vehicle.Flags flags, Vehicle.Flags2 flags2)
        {
            return ((effect.m_vehicleFlagsRequired | effect.m_vehicleFlagsForbidden) & flags) == effect.m_vehicleFlagsRequired &&
                   ((effect.m_vehicleFlagsRequired2 | effect.m_vehicleFlagsForbidden2) & flags2) == effect.m_vehicleFlagsRequired2 &&
                   effect.m_parkedFlagsRequired == VehicleParked.Flags.None;
        }

        // False only when RenderEffect would certainly return without drawing anything.
        private static bool CanBeVisible(View* view, EffectInfo effect, VehicleInfo info, Matrix4x4* body)
        {
            if ((object)effect == null) return false;
            if (s_effectsPatched) return true;
            var type = effect.GetType();
            if (type == typeof(LightEffect)) return CanBeVisible(view, (LightEffect)effect, info, body);
            if (type == typeof(MultiEffect))
            {
                var parts = ((MultiEffect)effect).m_effects;
                if (parts == null) return false;
                for (int i = 0; i < parts.Length; i++)
                    if (CanBeVisible(view, parts[i].m_effect, info, body)) return true;
                return false;
            }
            if (type == typeof(ParticleEffect))
            {
                var point = new Vector3(body->m03, body->m13, body->m23);
                return InRange(view, ref point, ((ParticleEffect)effect).m_maxVisibilityDistance) && Intersects(view, ref point, 100f);
            }
            return !s_silentEffects.Contains(type);
        }

        private static bool CanBeVisible(View* view, LightEffect light, VehicleInfo info, Matrix4x4* body)
        {
            if (light.m_batchedLight) return false;
            // By daylight the light's own switch-off threshold has faded it to exactly zero.
            if (view->DayLight >= Math.Max(light.m_offRange.x, light.m_offRange.y) + 0.011f) return false;

            var at = light.m_position;
            if (light.m_positionIndex >= 0)
            {
                var positions = info.m_lightPositions;
                if (positions == null || light.m_positionIndex >= positions.Length) return false;
                at = positions[light.m_positionIndex];
            }
            // The game may shift the light to an edge of the vehicle, so allow for its whole size.
            float x = body->m00 * at.x + body->m01 * at.y + body->m02 * at.z + body->m03 - view->Position.x;
            float y = body->m10 * at.x + body->m11 * at.y + body->m12 * at.z + body->m13 - view->Position.y;
            float z = body->m20 * at.x + body->m21 * at.y + body->m22 * at.z + body->m23 - view->Position.z;
            float reach = light.m_fadeEndDistance;
            if (light.m_alignment != 0) reach += Length(ref info.m_generatedInfo.m_size) + 10f;
            return x * x + y * y + z * z < reach * reach;
        }

        private static void BeforeLoop() => s_ready = RenderStage.Finish();

        private static void AfterLoop() => s_ready = false;

        private static bool Render(ref Vehicle vehicle, RenderManager.CameraInfo camera, ushort id)
        {
            if (!s_ready) return vehicle.RenderInstance(camera, id);
            ref var entry = ref s_entries[id];
            if (entry.Kind == Kind.Hidden) return false;
            // The simulation may have spawned or replaced the vehicle since the workers looked at it.
            if (entry.Kind <= Kind.Game || entry.InfoIndex != vehicle.m_infoIndex) return vehicle.RenderInstance(camera, id);

            var info = s_plainAIs[entry.InfoIndex].m_info;
            var infoManager = Singleton<InfoManager>.instance;
            var color = info.m_vehicleAI.GetColor(id, ref vehicle, infoManager.CurrentMode, infoManager.CurrentSubMode);
            color.a = entry.Blink;
            int variationMask = ~(1 << vehicle.m_gateIndex);
            var flags = vehicle.m_flags;
            if (entry.Kind == Kind.Near)
            {
                Vehicle.RenderInstance(camera, info, entry.Position, entry.Rotation, entry.Sway, entry.Light, entry.Tyre, entry.Velocity,
                    entry.Acceleration, color, flags, vehicle.m_flags2, variationMask, new InstanceID { Vehicle = id }, entry.Underground, entry.Overground);
                return true;
            }

            if (entry.Kind == Kind.LodWithEffects) RenderEffects(ref entry, ref vehicle, info, camera, id);

            var light = entry.Light;
            if ((flags & Vehicle.Flags.Inverted) != 0) light = new Vector4(light.y, light.x, light.w, light.z);
            ref var cached = ref s_colors[id];
            if (cached.Source.r != color.r || cached.Source.g != color.g || cached.Source.b != color.b)
            {
                cached.Source = color;
                cached.Linear = color.linear;
            }
            cached.Linear.w = color.a;

            bool mainMesh = true;
            var subMeshes = info.m_subMeshes;
            if (subMeshes != null)
            {
                for (int i = 0; i < subMeshes.Length; i++)
                {
                    ref var mesh = ref subMeshes[i];
                    if (((mesh.m_vehicleFlagsRequired | mesh.m_vehicleFlagsForbidden) & flags) == mesh.m_vehicleFlagsRequired &&
                        (mesh.m_variationMask & variationMask) == 0 && mesh.m_parkedFlagsRequired == VehicleParked.Flags.None)
                    {
                        if (mesh.m_subInfo != null) AddLod(camera, mesh.m_subInfo, ref entry, ref light, ref cached.Linear);
                    }
                    else if (mesh.m_subInfo == null) mainMesh = false;
                }
            }
            if (!mainMesh) return true;
            if (info.m_hasFourColorChannelsLod && entry.Overground)
            {
                info.m_vehicleAI.GetExtraColors(ref vehicle, out var color1, out var color2, out var color3);
                int at = info.m_lodCount * 4;
                info.m_lodColors[at + 1] = color1.linear;
                info.m_lodColors[at + 2] = color2.linear;
                info.m_lodColors[at + 3] = color3.linear;
            }
            AddLod(camera, info, ref entry, ref light, ref cached.Linear, info.m_hasFourColorChannelsLod ? 4 : 1);
            return true;
        }

        private static void RenderEffects(ref Entry entry, ref Vehicle vehicle, VehicleInfo info, RenderManager.CameraInfo camera, ushort id)
        {
            var area = new EffectInfo.SpawnArea(entry.Body, info.m_vehicleAI.GetEffectMeshData(), info.m_generatedInfo.m_tyres, info.m_lightPositions);
            var instance = new InstanceID { Vehicle = id };
            float timeDelta = Singleton<SimulationManager>.instance.m_simulationTimeDelta;
            var effects = info.m_effects;
            for (int i = 0; i < effects.Length; i++)
            {
                if (effects[i].m_effect != null && IsActive(ref effects[i], vehicle.m_flags, vehicle.m_flags2))
                    effects[i].m_effect.RenderEffect(instance, area, entry.Velocity, entry.Acceleration, 1f, -1f, timeDelta, camera);
            }
        }

        private static void AddLod(RenderManager.CameraInfo camera, VehicleInfoBase info, ref Entry entry, ref Vector4 light, ref Vector4 color, int colorStride = 1)
        {
            if (entry.Underground)
            {
                int i = info.m_undergroundLodCount;
                info.m_undergroundLodTransforms[i] = entry.Body;
                info.m_undergroundLodLightStates[i] = light;
                info.m_undergroundLodColors[i] = color;
                Extend(ref info.m_undergroundLodMin, ref info.m_undergroundLodMax, ref entry.Position);
                info.m_undergroundLodCount = i + 1;
                if (i + 1 == info.m_undergroundLodTransforms.Length) Vehicle.RenderUndergroundLod(camera, info);
            }
            if (entry.Overground)
            {
                int i = info.m_lodCount;
                info.m_lodTransforms[i] = entry.Body;
                info.m_lodLightStates[i] = light;
                info.m_lodColors[i * colorStride] = color;
                Extend(ref info.m_lodMin, ref info.m_lodMax, ref entry.Position);
                info.m_lodCount = i + 1;
                if (i + 1 == info.m_lodTransforms.Length) Vehicle.RenderLod(camera, info);
            }
        }

        private static void Extend(ref Vector3 min, ref Vector3 max, ref Vector3 point)
        {
            if (point.x < min.x) min.x = point.x;
            if (point.y < min.y) min.y = point.y;
            if (point.z < min.z) min.z = point.z;
            if (point.x > max.x) max.x = point.x;
            if (point.y > max.y) max.y = point.y;
            if (point.z > max.z) max.z = point.z;
        }
    }
}
