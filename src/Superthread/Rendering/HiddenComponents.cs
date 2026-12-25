using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ColossalFramework;
using ColossalFramework.UI;
using HarmonyLib;
using UnityEngine;

namespace Superthread.Rendering
{
    // Unity calls Update and LateUpdate on every interface component each frame, and all but a few
    // hundred of the tens of thousands in a city are hidden. The hidden ones have nothing to do there,
    // so they are disabled ("asleep") until they become visible. Their OnDisable and OnEnable are held
    // back, so neither they nor anything listening to them notices.
    internal static class HiddenComponents
    {
        private struct Candidate
        {
            public UIComponent Component;
            public int Frame;
        }

        // Kept in m_RenderOrder, which nothing uses while a component is hidden. Unity copies the field
        // to clones along with the disabled state, which is how AfterAwake recognises them.
        private const int Asleep = int.MinValue;

        private const int MaxPerFrame = 500;

        // Lets a component start and finish its first layout before it goes to sleep.
        private const int MinFrames = 3;

        private static readonly Assembly Framework = typeof(UIComponent).Assembly;
        private static readonly AccessTools.FieldRef<UIComponent, int> RenderOrder = AccessTools.FieldRefAccess<UIComponent, int>("m_RenderOrder");
        private static readonly AccessTools.FieldRef<UIComponent, bool> TracksParents = AccessTools.FieldRefAccess<UIComponent, bool>("m_ParentVisibilityCacheInitialized");
        private static readonly Action<UIComponent, bool> UpdateHierarchy =
            (Action<UIComponent, bool>)Delegate.CreateDelegate(typeof(Action<UIComponent, bool>), AccessTools.Method(typeof(UIComponent), "UpdateComponentHierarchy"));

        private static readonly Dictionary<Type, bool> s_canSleep = new Dictionary<Type, bool>();
        private static readonly Queue<Candidate> s_candidates = new Queue<Candidate>();
        private static bool s_inCity;
        private static bool s_active;
        private static bool s_switching;

        public static void Patch(Harmony harmony)
        {
            foreach (string name in new[] { "InitializeParentVisibilityCache", "RefreshParentVisibilityCache", "ReleaseParentVisibilityCache" })
                harmony.Patch(AccessTools.Method(typeof(UIComponent), name), prefix: Own(nameof(BeforeVisibilityChange)), postfix: Own(nameof(AfterVisibilityChange)));

            foreach (var type in Framework.GetTypes().Where(CanSleep))
            {
                PatchDeclared(harmony, type, "Awake", postfix: Own(nameof(AfterAwake)));
                PatchDeclared(harmony, type, "OnEnable", prefix: Own(nameof(BeforeEnable)), postfix: Own(nameof(AfterEnable)));
                PatchDeclared(harmony, type, "OnDisable", prefix: Own(nameof(BeforeDisable)));
                PatchDeclared(harmony, type, "OnDestroy", prefix: Own(nameof(BeforeDestroy)));
            }

            // What else looks at the enabled state of a component that may be hidden.
            var transpiler = Own(nameof(EnabledTranspiler));
            harmony.Patch(AccessTools.PropertyGetter(typeof(UIComponent), nameof(UIComponent.isEnabled)), transpiler: transpiler);
            harmony.Patch(AccessTools.Method(typeof(UIScrollablePanel), "AutoArrange"), transpiler: transpiler);
            harmony.Patch(AccessTools.Method(typeof(UIScrollablePanel), "CalculateMinChildPosition"), transpiler: transpiler);
        }

        private static HarmonyMethod Own(string name) => new HarmonyMethod(typeof(HiddenComponents), name);

        private static void PatchDeclared(Harmony harmony, Type type, string name, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            var method = AccessTools.DeclaredMethod(type, name, Type.EmptyTypes);
            if (method != null) harmony.Patch(method, prefix, postfix);
        }

        public static void Start()
        {
            s_inCity = true;
            Apply();
        }

        public static void Stop()
        {
            s_inCity = false;
            Apply();
        }

        public static void Apply()
        {
            bool active = s_inCity && Settings.Current.SleepingInterface && UiRendering.CanSkipHidden;
            if (active == s_active) return;
            s_active = active;
            if (active)
            {
                foreach (var component in Resources.FindObjectsOfTypeAll<UIComponent>()) Enqueue(component);
            }
            else
            {
                s_candidates.Clear();
                WakeAll();
            }
        }

        public static bool IsAsleep(UIComponent component) => RenderOrder(component) == Asleep;

        public static void WakeAll()
        {
            foreach (var component in Resources.FindObjectsOfTypeAll<UIComponent>())
            {
                if (!IsAsleep(component)) continue;
                FindMovedChildren(component);
                Wake(component);
                Enqueue(component);
            }
        }

        public static void Step()
        {
            for (int i = 0; i < MaxPerFrame && s_candidates.Count > 0 && Time.frameCount - s_candidates.Peek().Frame >= MinFrames; i++)
            {
                var component = s_candidates.Dequeue().Component;
                if (component != null && !component.isVisible && TracksParents(component) && component.isActiveAndEnabled && IsOutsideMods(component))
                    Sleep(component);
            }
        }

        private static void Enqueue(UIComponent component)
        {
            if (s_active && CanSleep(component.GetType()))
                s_candidates.Enqueue(new Candidate { Component = component, Frame = Time.frameCount });
        }

        private static void Sleep(UIComponent component)
        {
            RenderOrder(component) = Asleep;
            Switch(component, false);
        }

        private static void Wake(UIComponent component)
        {
            RenderOrder(component) = 0;
            // Unity does not tell a disabled component that its object was deactivated.
            if (!component.gameObject.activeInHierarchy) component.OnDisable();
            Switch(component, true);
        }

        private static void Switch(UIComponent component, bool enabled)
        {
            s_switching = true;
            try
            {
                component.enabled = enabled;
            }
            finally
            {
                s_switching = false;
            }
        }

        // Drop-downs, scroll bars, tab strips and the like also do something in Update while they are
        // hidden. UIPanel only does once it is visible.
        private static bool CanSleep(Type type)
        {
            if (s_canSleep.TryGetValue(type, out bool result)) return result;
            result = type.Assembly == Framework && typeof(UIComponent).IsAssignableFrom(type) &&
                IsHarmless(type.GetMethod("Update")) && IsHarmless(type.GetMethod("LateUpdate"));
            return s_canSleep[type] = result;
        }

        private static bool IsHarmless(MethodInfo update) => update.DeclaringType == typeof(UIComponent) || update.DeclaringType == typeof(UIPanel);

        // Mods' panels have layouts of their own, which skip disabled children.
        private static bool IsOutsideMods(UIComponent component)
        {
            for (var parent = component.parent; parent != null; parent = parent.parent)
                if (parent.GetType().Assembly != Framework) return false;
            return true;
        }

        // Update notices when a mod has moved children by their transforms. Here a child may have left and
        // come back in the meantime, or another one may have taken its place.
        private static void FindMovedChildren(UIComponent component)
        {
            bool moved = false;
            for (int i = component.components.Count - 1; i >= 0; i--)
            {
                var child = component.components[i];
                if (child != null && child.parent == component && child.transform.parent == component.transform) continue;
                moved = true;
                if (child != null) component.RemoveUIComponent(child);
            }
            UpdateHierarchy(component, moved);
        }

        private static void BeforeVisibilityChange(UIComponent __instance)
        {
            if (s_active && IsAsleep(__instance)) FindMovedChildren(__instance);
        }

        // Runs for a component and everything in it whose visibility changes, before their events do.
        private static void AfterVisibilityChange(UIComponent __instance)
        {
            if (!s_active) return;
            if (__instance.isVisible || !TracksParents(__instance))
            {
                if (IsAsleep(__instance)) Wake(__instance);
            }
            else if (!IsAsleep(__instance))
            {
                Enqueue(__instance);
            }
        }

        // A clone of a component that was asleep: it has never been enabled, so this is no waking up.
        private static void AfterAwake(UIComponent __instance, MethodBase __originalMethod)
        {
            if (!IsAsleep(__instance) || __instance.GetType().GetMethod("Awake").DeclaringType != __originalMethod.DeclaringType) return;
            RenderOrder(__instance) = -1;
            __instance.enabled = true;
        }

        private static bool BeforeEnable(UIComponent __instance)
        {
            if (s_switching) return false;
            if (!IsAsleep(__instance)) return true;
            // Something else enabled it.
            RenderOrder(__instance) = 0;
            return false;
        }

        private static void AfterEnable(UIComponent __instance)
        {
            if (!s_switching) Enqueue(__instance);
        }

        private static bool BeforeDisable() => !s_switching;

        private static void BeforeDestroy(UIComponent __instance)
        {
            if (!IsAsleep(__instance)) return;
            RenderOrder(__instance) = 0;
            __instance.OnDisable();
        }

        private static IEnumerable<CodeInstruction> EnabledTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var target = AccessTools.PropertyGetter(typeof(Behaviour), nameof(Behaviour.enabled));
            var result = Patcher.Redirect(instructions, m => m == target, AccessTools.Method(typeof(HiddenComponents), nameof(IsEnabled)), out int count);
            if (count != 1) Log.Warning($"Unexpected {original.DeclaringType?.Name}.{original.Name} shape: {count} enabled checks rewritten");
            return result;
        }

        private static bool IsEnabled(UIComponent component) => component.enabled || IsAsleep(component);
    }
}
