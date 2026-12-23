using System;
using System.Linq;
using ColossalFramework;
using ColossalFramework.Math;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Rendering
{
    // Props and trees that belong to buildings and roads. The workers decide which of them are
    // visible and in which way; the main thread draws the resulting list.
    internal static unsafe class Scenery
    {
        public const byte StartColor = 4;
        public const byte EndColor = 5;

        public enum Kind : byte
        {
            PropNear,
            PropLod,
            PropGame,
            PropGameOnTerrain,
            TreeNear,
            TreeLod,
        }

        public struct Item
        {
            public Kind Kind;

            // Which of the prefab's four colors, or StartColor/EndColor.
            public byte ColorIndex;
            public bool KeepLight;
            public bool DisableRuined;
            public bool AtEnd;
            public PropInfo Prop;
            public TreeInfo Tree;
            public Vector3 Position;
            public float Angle;
            public float Scale;
            public float Light;
            public uint Id;
            public Vector4 TreeColor;
        }

        public sealed class ItemList
        {
            public Item[] Items = new Item[1024];
            public int Count;

            public ref Item Add()
            {
                if (Count == Items.Length) Array.Resize(ref Items, Count * 2);
                return ref Items[Count++];
            }
        }

        private struct LinearColor
        {
            public Color Source;
            public Vector4 Linear;
        }

        private static LinearColor[] s_colors;

        private const DistrictPolicies.Event TeamAds = DistrictPolicies.Event.Team01Ad | DistrictPolicies.Event.Team02Ad | DistrictPolicies.Event.Team03Ad |
            DistrictPolicies.Event.Team04Ad | DistrictPolicies.Event.Team05Ad | DistrictPolicies.Event.Team06Ad | DistrictPolicies.Event.Team07Ad;

        public static bool Prepare()
        {
            var methods = AccessTools.GetDeclaredMethods(typeof(PropInstance)).Concat(AccessTools.GetDeclaredMethods(typeof(TreeInstance)))
                .Where(m => m.IsStatic && m.Name == nameof(PropInstance.RenderInstance))
                .Concat(AccessTools.GetDeclaredMethods(typeof(PropInfo)).Where(m => m.Name == nameof(PropInfo.GetVariation) || m.Name == nameof(PropInfo.GetColor)));
            foreach (var method in methods)
                if (RenderStage.IsPatchedByOthers(method)) return false;

            s_colors = new LinearColor[PrefabCollection<PropInfo>.PrefabCount() * 4];
            return true;
        }

        public static void Release() => s_colors = null;

        // PropInfo.GetVariation. Null for a sports team's ad: the game recolors the ad's prefab each
        // time it picks one, which has to happen on the main thread.
        public static PropInfo Variation(PropInfo info, ref Randomizer random, ref District district, ref DistrictPark park, bool campus)
        {
            var variations = info.m_variations;
            if (variations == null || variations.Length == 0) return info;
            int pick = random.Int32(100u);
            for (int i = 0; i < variations.Length; i++)
            {
                ref var variation = ref variations[i];
                var ad = variation.m_eventPolicy;
                bool allowed = true;
                if (variation.m_requirePolicy && ad != DistrictPolicies.Event.None)
                {
                    if (campus && park.m_eventPolicies != DistrictPolicies.Event.None)
                    {
                        allowed = (park.m_eventPolicies & ad) != 0 &&
                                  ((ad & TeamAds) == 0 || (park.m_eventPolicies & DistrictPolicies.Event.SponsorAd) == 0);
                    }
                    else allowed = (district.m_eventPolicies & ad) != 0;
                }
                if (allowed) pick -= variation.m_probability;
                if (pick >= 0 || (object)variation.m_finalProp == null) continue;
                return (ad & TeamAds) != 0 ? null : Variation(variation.m_finalProp, ref random, ref district, ref park, campus);
            }
            return info;
        }

        // Needs textures or colors that only the owner's own code provides.
        public static bool IsSpecial(PropInfo info) => info.m_requireWaterMap || info.m_eventBillboard || info.m_dynamicColor;

        // PropInstance.RenderInstance up to the drawing. The caller has checked the distance.
        public static void AddProp(View* view, ItemList list, PropInfo info, ref Vector3 position, float scale, float angle, int color, bool dark, bool active, uint id)
        {
            if (!info.m_prefabInitialized) return;
            active |= info.m_alwaysActive;
            bool game = info.m_hasEffects && active;
            if (!game && (!info.m_hasRenderer || (view->LayerMask & (1 << info.m_prefabDataLayer)) == 0)) return;

            ref var item = ref list.Add();
            item.Prop = info;
            item.Tree = null;
            item.ColorIndex = (byte)color;
            item.Position = position;
            item.Scale = scale;
            item.Angle = angle;
            item.Id = id;
            item.KeepLight = !dark;
            item.Light = 0f;
            if (info.m_requireHeightMap) item.Kind = Kind.PropGameOnTerrain;
            else if (game || (object)info.m_lodMaterialCombined == null) item.Kind = Kind.PropGame;
            else
            {
                item.Kind = !BuildingDecoration.m_ForceLowLod && view->InRange(ref position, info.m_lodRenderDistance) ? Kind.PropNear : Kind.PropLod;
                if (!view->Normal) return;
                item.KeepLight = false;
                if (active) item.Light = Illumination(view, info, id);
            }
        }

        private static float Illumination(View* view, PropInfo info, uint id)
        {
            if (info.m_illuminationOffRange.x >= 1000f && info.m_illuminationBlinkType == LightEffect.BlinkType.None) return 1f;
            var random = new Randomizer(id & 0xFFFFFF);
            float off = info.m_illuminationOffRange.x + random.Int32(100000u) * 1E-05f * (info.m_illuminationOffRange.y - info.m_illuminationOffRange.x);
            float light = MathUtils.SmoothStep(off + 0.01f, off - 0.01f, view->DayLight);
            if (info.m_illuminationBlinkType == LightEffect.BlinkType.None) return light;
            var blink = LightEffect.GetBlinkVector(info.m_illuminationBlinkType);
            float time = off * 3.71f + view->SimulationTimer / blink.w;
            time = (time - (float)Math.Floor(time)) * blink.w;
            return light * (1f - MathUtils.SmoothStep(blink.x, blink.y, time) * MathUtils.SmoothStep(blink.w, blink.z, time));
        }

        // TreeInstance.RenderInstance up to the drawing.
        public static void AddTree(View* view, ItemList list, TreeInfo info, ref Vector3 position, float scale, float brightness, bool dark, bool disableRuined)
        {
            if (!info.m_prefabInitialized) return;
            ref var item = ref list.Add();
            item.Prop = null;
            item.Tree = info;
            item.Position = position;
            item.Scale = scale;
            item.KeepLight = !dark;
            item.Light = 0f;
            item.DisableRuined = disableRuined;
            var color = info.m_defaultColor;
            color.r *= brightness;
            color.g *= brightness;
            color.b *= brightness;
            if ((object)info.m_lodMesh1 == null || view->InRange(ref position, info.m_lodRenderDistance)) item.Kind = Kind.TreeNear;
            else
            {
                item.Kind = Kind.TreeLod;
                item.Position.y += info.m_generatedInfo.m_center.y * (scale - 1f);
                color.r = Linear(color.r);
                color.g = Linear(color.g);
                color.b = Linear(color.b);
            }
            color.a = Singleton<WeatherManager>.instance.GetWindSpeed(item.Position);
            item.TreeColor = color;
        }

        // Mathf.GammaToLinearSpace, which is Unity API and so not for worker threads.
        private static float Linear(float value)
        {
            if (value <= 0.04045f) return value / 12.92f;
            if (value < 1f) return (float)Math.Pow((value + 0.055f) / 1.055f, 2.4f);
            return value == 1f ? 1f : (float)Math.Pow(value, 2.2f);
        }

        public static Color ColorOf(PropInfo info, int index)
        {
            switch (index)
            {
                case 1: return info.m_color1;
                case 2: return info.m_color2;
                case 3: return info.m_color3;
                default: return info.m_color0;
            }
        }

        // PropNear, PropLod and the trees; the other kinds need arguments that differ per owner.
        public static void Draw(RenderManager.CameraInfo camera, ref Item item, Vector4 objectIndex, Color color)
        {
            if (!item.KeepLight) objectIndex.z = item.Light;
            switch (item.Kind)
            {
                case Kind.PropNear:
                    DrawNearProp(ref item, ref objectIndex, ref color);
                    break;
                case Kind.PropLod:
                    AddLodProp(camera, ref item, ref objectIndex, ref color);
                    break;
                case Kind.TreeNear:
                    DrawNearTree(ref item, ref objectIndex);
                    break;
                case Kind.TreeLod:
                    AddLodTree(camera, ref item, ref objectIndex);
                    break;
            }
        }

        private static void DrawNearProp(ref Item item, ref Vector4 objectIndex, ref Color color)
        {
            var info = item.Prop;
            float cos = (float)Math.Cos(item.Angle) * item.Scale, sin = (float)Math.Sin(item.Angle) * item.Scale;
            var matrix = new Matrix4x4
            {
                m00 = cos, m02 = -sin, m03 = item.Position.x,
                m11 = item.Scale, m13 = item.Position.y,
                m20 = sin, m22 = cos, m23 = item.Position.z,
                m33 = 1f,
            };
            var props = Singleton<PropManager>.instance;
            var block = props.m_materialBlock;
            block.Clear();
            block.SetColor(props.ID_Color, color);
            block.SetVector(props.ID_ObjectIndex, objectIndex);
            if (info.m_rollLocation != null)
            {
                info.m_material.SetVectorArray(props.ID_RollLocation, info.m_rollLocation);
                info.m_material.SetVectorArray(props.ID_RollParams, info.m_rollParams);
            }
            props.m_drawCallData.m_defaultCalls++;
            Graphics.DrawMesh(info.m_mesh, matrix, info.m_material, info.m_prefabDataLayer, null, 0, block);
        }

        private static void AddLodProp(RenderManager.CameraInfo camera, ref Item item, ref Vector4 objectIndex, ref Color color)
        {
            var info = item.Prop;
            int i = info.m_lodCount;
            info.m_lodLocations[i] = new Vector4(item.Position.x, item.Position.y, item.Position.z, item.Angle);
            objectIndex.w = item.Scale;
            info.m_lodObjectIndices[i] = objectIndex;
            if (item.ColorIndex < StartColor)
            {
                ref var cached = ref s_colors[info.m_prefabDataIndex * 4 + item.ColorIndex];
                if (cached.Source.r != color.r || cached.Source.g != color.g || cached.Source.b != color.b || cached.Source.a != color.a)
                {
                    cached.Source = color;
                    cached.Linear = color.linear;
                }
                info.m_lodColors[i] = cached.Linear;
            }
            else info.m_lodColors[i] = color.linear;
            View.Extend(ref info.m_lodMin, ref info.m_lodMax, ref item.Position);
            info.m_lodCount = i + 1;
            if (i + 1 == info.m_lodLocations.Length) PropInstance.RenderLod(camera, info);
        }

        private static void DrawNearTree(ref Item item, ref Vector4 objectIndex)
        {
            var info = item.Tree;
            var matrix = new Matrix4x4
            {
                m00 = item.Scale, m03 = item.Position.x,
                m11 = item.Scale, m13 = item.Position.y,
                m22 = item.Scale, m23 = item.Position.z,
                m33 = 1f,
            };
            var trees = Singleton<TreeManager>.instance;
            var block = trees.m_materialBlock;
            block.Clear();
            block.SetColor(trees.ID_Color, item.TreeColor);
            block.SetVector(trees.ID_ObjectIndex, objectIndex);
            block.SetFloat(trees.ID_DisableRuined, item.DisableRuined ? 1f : 0f);
            trees.m_drawCallData.m_defaultCalls++;
            Graphics.DrawMesh(info.m_mesh, matrix, info.m_material, info.m_prefabDataLayer, null, 0, block);
        }

        private static void AddLodTree(RenderManager.CameraInfo camera, ref Item item, ref Vector4 objectIndex)
        {
            var info = item.Tree;
            int i = info.m_lodCount;
            info.m_lodLocations[i] = new Vector4(item.Position.x, item.Position.y, item.Position.z, item.Scale);
            info.m_lodColors[i] = item.TreeColor;
            info.m_lodObjectIndices[i] = objectIndex;
            info.m_lodDisableRuined[i] = item.DisableRuined ? 1f : 0f;
            View.Extend(ref info.m_lodMin, ref info.m_lodMax, ref item.Position);
            info.m_lodCount = i + 1;
            if (i + 1 == info.m_lodLocations.Length) TreeInstance.RenderLod(camera, info);
        }
    }
}
