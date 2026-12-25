using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ColossalFramework;
using ColossalFramework.UI;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Rendering
{
    // The game rebuilds the mesh of its whole interface whenever any component says it changed. Hidden
    // build buttons and panels, and the clock's progress bar, say so every frame. Those changes wait
    // for the next rebuild, which something visible usually asks for, or MaxDelay at the latest.
    internal static class UiRendering
    {
        private const float MaxDelay = 0.1f;

        private static readonly PoolList<UIFont> DirtyFonts = (PoolList<UIFont>)AccessTools.Field(typeof(UIFontManager), "sDirty").GetValue(null);
        private static readonly PoolList<UIFont> RebuildList = (PoolList<UIFont>)AccessTools.Field(typeof(UIFontManager), "sRebuildList").GetValue(null);
        private static readonly AccessTools.FieldRef<UIView, bool> IsDirty = AccessTools.FieldRefAccess<UIView, bool>("m_IsDirty");
        private static readonly AccessTools.FieldRef<UIComponent, bool> IsVisible = AccessTools.FieldRefAccess<UIComponent, bool>("m_IsVisible");
        private static readonly AccessTools.FieldRef<UIComponent, int> RenderOrder = AccessTools.FieldRefAccess<UIComponent, int>("m_RenderOrder");
        private static readonly MethodInfo TopLevelComponents = AccessTools.Method(typeof(UIView), "GetTopLevelComponents");
        private static readonly MethodInfo UpdateRenderOrder = AccessTools.Method(typeof(UIView), "UpdateRenderOrder");

        private static UIView s_waiting;
        private static float s_lastRebuild;
        private static object s_checkedCallbacks;
        private static bool s_callbacksNeedDirtyFont = true;

        // The bar that fills up behind the date as the day passes.
        private static UIComponent s_clock;

        private static bool s_orderHidden;

        // FPS Booster renames the interface's Update methods and skips hidden components itself.
        public static bool CanSkipHidden { get; } = AccessTools.DeclaredMethod(typeof(UIComponent), "Update") != null;

        public static void Patch(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(UIFontManager), nameof(UIFontManager.RebuildDynamicFonts)),
                prefix: new HarmonyMethod(typeof(UiRendering), nameof(BeforeRebuildCheck)));
            harmony.Patch(AccessTools.Method(typeof(UIComponent), nameof(UIComponent.Invalidate)),
                transpiler: new HarmonyMethod(typeof(UiRendering), nameof(InvalidateTranspiler)));
            harmony.Patch(AccessTools.PropertySetter(typeof(UIComponent), nameof(UIComponent.isVisible)),
                prefix: new HarmonyMethod(typeof(UiRendering), nameof(BeforeVisibilityChange)));
            harmony.Patch(AccessTools.PropertySetter(typeof(UITextComponent), nameof(UITextComponent.textColor)),
                prefix: new HarmonyMethod(typeof(UiRendering), nameof(BeforeTextColorChange)));

            if (!CanSkipHidden) return;
            harmony.Patch(AccessTools.Method(typeof(UIComponent), nameof(UIComponent.Raycast), new[] { typeof(Ray), typeof(IList<UIHitInfo>) }),
                prefix: new HarmonyMethod(typeof(UiRendering), nameof(BeforeRaycast)));
            harmony.Patch(AccessTools.Method(typeof(UIComponent), "SetRenderOrder"),
                prefix: new HarmonyMethod(typeof(UiRendering), nameof(BeforeSetRenderOrder)));
            harmony.Patch(AccessTools.Method(typeof(UIView), "OnResolutionChanged", new[] { typeof(Vector2), typeof(Vector2) }),
                prefix: new HarmonyMethod(typeof(UiRendering), nameof(BeforeResolutionChange)));
            HiddenComponents.Patch(harmony);
        }

        public static void Prepare()
        {
            var panel = UIView.Find<UIPanel>("PanelTime");
            s_clock = panel != null ? panel.Find<UISprite>("Sprite") : null;
        }

        private static IEnumerable<CodeInstruction> InvalidateTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var target = AccessTools.Method(typeof(UIView), nameof(UIView.Invalidate));
            var list = instructions.ToList();
            int at = list.FindIndex(i => i.Calls(target));
            if (at < 0)
            {
                Log.Warning("Unexpected UIComponent.Invalidate shape; the interface keeps rebuilding every frame");
                return list;
            }
            list[at].opcode = OpCodes.Call;
            list[at].operand = AccessTools.Method(typeof(UiRendering), nameof(Invalidate));
            list.Insert(at, new CodeInstruction(OpCodes.Ldarg_0));
            return list;
        }

        private static void Invalidate(UIView view, UIComponent component)
        {
            bool canWait = (object)component == s_clock || !component.isVisible;
            if (canWait && Settings.Current.FastRendering && ((object)s_waiting == null || (object)s_waiting == view)) s_waiting = view;
            else view.Invalidate();
        }

        // A component that hides itself reports the change when it already counts as hidden.
        private static void BeforeVisibilityChange(UIComponent __instance, bool value)
        {
            if (value == IsVisible(__instance)) return;
            var view = __instance.GetUIView();
            if (view != null) view.Invalidate();
        }

        // The hidden hotel chain panel sets the colour its label already has every frame, which measures
        // the label again and with that marks its font dirty.
        private static bool BeforeTextColorChange(UITextComponent __instance, Color32 value)
        {
            var current = __instance.textColor;
            return !Settings.Current.FastRendering || current.r != value.r || current.g != value.g || current.b != value.b || current.a != value.a;
        }

        // Finds what is under the mouse. The original goes through hidden components as well, although
        // neither they nor anything in them can be hit.
        private static bool BeforeRaycast(UIComponent __instance) => __instance.isVisible || !Settings.Current.FastRendering;

        // Numbers all components in drawing order before each rebuild. What is inside a hidden one gets
        // its numbers in the rebuild that shows it.
        private static bool BeforeSetRenderOrder(UIComponent __instance, ref int order)
        {
            if (HiddenComponents.IsAsleep(__instance)) return false;
            if (__instance.isVisibleSelf || s_orderHidden || !Settings.Current.FastRendering) return true;
            RenderOrder(__instance) = ++order;
            return false;
        }

        // Scales every component, hidden or not, in drawing order.
        private static void BeforeResolutionChange(UIView __instance)
        {
            HiddenComponents.WakeAll();
            s_orderHidden = true;
            using (var components = (PoolList<UIComponent>)TopLevelComponents.Invoke(__instance, null))
                UpdateRenderOrder.Invoke(__instance, new object[] { components });
            s_orderHidden = false;
        }

        // The two managers that ask for the characters of city, street and district names return unless
        // their font is dirty. Other listeners may not.
        private static bool CallbacksNeedDirtyFont()
        {
            var callbacks = UIFontManager.callbackRequestCharacterInfo;
            if ((object)callbacks != s_checkedCallbacks)
            {
                s_checkedCallbacks = callbacks;
                s_callbacksNeedDirtyFont = callbacks == null || callbacks.GetInvocationList().All(c => c.Target is DistrictManager || c.Target is InstanceManager);
            }
            return s_callbacksNeedDirtyFont;
        }

        // UIView.LateUpdate calls this right before it checks whether it has to rebuild. With no dirty
        // font the original walks every text component in the game without doing anything.
        private static bool BeforeRebuildCheck(ref bool __result)
        {
            HiddenComponents.Step();
            if ((object)s_waiting != null)
            {
                float now = Time.realtimeSinceStartup;
                if (s_waiting == null) s_waiting = null;
                else if (IsDirty(s_waiting) || now - s_lastRebuild >= MaxDelay)
                {
                    s_waiting.Invalidate();
                    s_waiting = null;
                    s_lastRebuild = now;
                }
            }

            if (!Settings.Current.FastRendering || DirtyFonts.Count > 0 || !CallbacksNeedDirtyFont()) return true;
            RebuildList.Clear();
            __result = false;
            return false;
        }
    }
}
