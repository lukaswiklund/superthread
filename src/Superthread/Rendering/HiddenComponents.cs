using System;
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
        private static readonly AccessTools.FieldRef<UIComponent, bool> ParentsVisible = AccessTools.FieldRefAccess<UIComponent, bool>("m_CachedParentsVisible");
        private static readonly MethodInfo EnabledGetter = AccessTools.PropertyGetter(typeof(Behaviour), nameof(Behaviour.enabled));
        private static readonly string[] Lifecycle = { "Awake", "OnEnable", "OnDisable", "OnDestroy" };
        private static readonly Action<UIComponent, bool> UpdateHierarchy =
            (Action<UIComponent, bool>)Delegate.CreateDelegate(typeof(Action<UIComponent, bool>), AccessTools.Method(typeof(UIComponent), "UpdateComponentHierarchy"));

        private static readonly Dictionary<short, OpCode> Codes =
            typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => (OpCode)f.GetValue(null)).ToDictionary(c => c.Value);

        // The metadata table in the top byte of a call's token.
        private const byte MemberReference = 0x0A;

        private static readonly Dictionary<Type, bool> s_adapted = new Dictionary<Type, bool>();
        private static readonly Queue<Candidate> s_candidates = new Queue<Candidate>();
        private static Harmony s_harmony;
        private static bool s_inCity;
        private static bool s_active;
        private static bool s_switching;

        public static void Patch(Harmony harmony)
        {
            s_harmony = harmony;
            s_adapted.Clear();
            foreach (string name in new[] { "InitializeParentVisibilityCache", "RefreshParentVisibilityCache" })
                harmony.Patch(AccessTools.Method(typeof(UIComponent), name), prefix: Own(nameof(BeforeVisibilityChange)), postfix: Own(nameof(AfterVisibilityChange)));
            harmony.Patch(AccessTools.Method(typeof(UIComponent), "ReleaseParentVisibilityCache"), prefix: Own(nameof(BeforeRelease)), postfix: Own(nameof(AfterVisibilityChange)));

            foreach (var type in Framework.GetTypes().Where(t => typeof(UIComponent).IsAssignableFrom(t))) PatchLifecycle(type);

            // What else looks at the enabled state of a component that may be hidden.
            var transpiler = Own(nameof(EnabledTranspiler));
            harmony.Patch(AccessTools.PropertyGetter(typeof(UIComponent), nameof(UIComponent.isEnabled)), transpiler: transpiler);
            harmony.Patch(AccessTools.Method(typeof(UIScrollablePanel), "AutoArrange"), transpiler: transpiler);
            harmony.Patch(AccessTools.Method(typeof(UIScrollablePanel), "CalculateMinChildPosition"), transpiler: transpiler);
        }

        private static HarmonyMethod Own(string name) => new HarmonyMethod(typeof(HiddenComponents), name);

        private static void PatchLifecycle(Type type)
        {
            PatchDeclared(type, "Awake", postfix: Own(nameof(AfterAwake)));
            PatchDeclared(type, "OnEnable", prefix: Own(nameof(BeforeEnable)), postfix: Own(nameof(AfterEnable)));
            PatchDeclared(type, "OnDisable", prefix: Own(nameof(BeforeDisable)));
            PatchDeclared(type, "OnDestroy", prefix: Own(nameof(BeforeDestroy)));
        }

        private static void PatchDeclared(Type type, string name, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            var method = AccessTools.DeclaredMethod(type, name, Type.EmptyTypes);
            if (method != null) s_harmony.Patch(method, prefix, postfix);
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
                if (component == null || !IsIdle(component) || !component.isActiveAndEnabled || !CanSleep(component)) continue;
                if (HasOpenPopup(component)) Enqueue(component);
                else Sleep(component);
            }
        }

        private static void Enqueue(UIComponent component)
        {
            if (s_active) s_candidates.Enqueue(new Candidate { Component = component, Frame = Time.frameCount });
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

        private static bool IsIdle(UIComponent component) => TracksParents(component) && !IsShown(component, ParentsVisible(component));

        // A mod's own component may show itself in Update, so it only counts as hidden inside something hidden.
        private static bool IsShown(UIComponent component, bool parentsVisible) =>
            parentsVisible && (component.isVisibleSelf || component.GetType().Assembly != Framework);

        // What mods add to the game's windows needs no updates while those are hidden. FPS Booster skips
        // them too. Windows of a mod's own type may do other work in Update.
        private static bool CanSleep(UIComponent component)
        {
            if (!IsAdapted(component.GetType())) return false;
            var top = component;
            while (top.parent != null)
            {
                top = top.parent;
                if (!IsAdapted(top.GetType())) return false;
            }
            return component.GetType().Assembly == Framework || top.GetType().Assembly == Framework;
        }

        private static bool IsAdapted(Type type)
        {
            if (type.Assembly == Framework) return true;
            if (!s_adapted.TryGetValue(type, out bool result))
                s_adapted[type] = result = IsAdapted(type.BaseType) && Adapt(type);
            return result;
        }

        // Mods' layouts skip disabled children, so they get to see sleeping ones as enabled. Types that
        // cannot be adapted stay on, with everything in them.
        private static bool Adapt(Type type)
        {
            try
            {
                var nested = type.GetNestedTypes(AccessTools.all);
                if (nested.Any(t => t.IsGenericType)) return false;
                var declared = AccessTools.GetDeclaredMethods(type);
                var patched = declared.Where(m => Lifecycle.Contains(m.Name) && m.GetParameters().Length == 0).ToList();
                if (patched.Any(m => !m.IsVirtual) || declared.Any(m => m.Name == "OnGUI" || m.Name == "FixedUpdate" || OptsOut(m))) return false;

                var readers = new List<MethodInfo>();
                foreach (var method in declared.Concat(nested.SelectMany(AccessTools.GetDeclaredMethods)))
                {
                    if (method.IsGenericMethod) return false;
                    var calls = Calls(method).Where(m => m.DeclaringType == typeof(Behaviour)).ToList();
                    if (calls.Any(m => m.Name != EnabledGetter.Name)) return false;
                    if (calls.Count > 0) readers.Add(method);
                }
                // Harmony cannot patch these reliably.
                if (type.IsGenericType && patched.Count + readers.Count > 0) return false;

                PatchLifecycle(type);
                foreach (var reader in readers) s_harmony.Patch(reader, transpiler: Own(nameof(EnabledTranspiler)));
                return true;
            }
            catch (Exception e)
            {
                Log.Warning($"Hidden {type.FullName} components stay on: {e.Message}");
                return false;
            }
        }

        // How mods tell FPS Booster that a component needs its updates while hidden. Each has its own copy of the attribute.
        private static bool OptsOut(MethodInfo method) =>
            method.GetCustomAttributes(false).Any(a => a.GetType().Name.Contains("FPSBoosterSkipOptimizations"));

        // The methods of other assemblies that a method calls. Harmony's own reader (PatchProcessor.ReadMethodBody)
        // also imports the types of local variables, and the game's Mono crashes on some of those.
        private static IEnumerable<MethodBase> Calls(MethodInfo method)
        {
            var typeArguments = method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
            byte[] il = method.GetMethodBody()?.GetILAsByteArray() ?? new byte[0];
            for (int i = 0; i < il.Length;)
            {
                int value = il[i++];
                var code = Codes[(short)(value == 0xFE ? value << 8 | il[i++] : value)];
                if ((code == OpCodes.Call || code == OpCodes.Callvirt) && il[i + 3] == MemberReference)
                    yield return method.Module.ResolveMethod(BitConverter.ToInt32(il, i), typeArguments, null);
                i += OperandSize(code, il, i);
            }
        }

        private static int OperandSize(OpCode code, byte[] il, int position)
        {
            switch (code.OperandType)
            {
                case OperandType.InlineNone: return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: return 1;
                case OperandType.InlineVar: return 2;
                case OperandType.InlineI8:
                case OperandType.InlineR: return 8;
                case OperandType.InlineSwitch: return 4 + 4 * BitConverter.ToInt32(il, position);
                default: return 4;
            }
        }

        // Closes in Update once something else is clicked.
        private static bool HasOpenPopup(UIComponent component) =>
            (component is UIDropDown || component is UICheckboxDropDown || component is UIColorField) &&
            (UnityEngine.Object)AccessTools.Field(component.GetType(), "m_Popup").GetValue(component) != null;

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

        // Only when it is about to show: this also runs while a child is being added, which has no place
        // among the others yet and would end up first.
        private static void BeforeVisibilityChange(UIComponent __instance, bool parentVisible)
        {
            if (IsAsleep(__instance) && IsShown(__instance, parentVisible)) FindMovedChildren(__instance);
        }

        private static void BeforeRelease(UIComponent __instance)
        {
            if (IsAsleep(__instance)) FindMovedChildren(__instance);
        }

        // Runs for a component and everything in it whose visibility changes, before their events do.
        private static void AfterVisibilityChange(UIComponent __instance)
        {
            if (!IsIdle(__instance))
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
            if (!IsAsleep(__instance) || AccessTools.Method(__instance.GetType(), "Awake", Type.EmptyTypes).DeclaringType != __originalMethod.DeclaringType) return;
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
            var result = Patcher.Redirect(instructions, m => m == EnabledGetter, AccessTools.Method(typeof(HiddenComponents), nameof(IsEnabled)), out int count);
            if (count == 0) Log.Warning($"Unexpected {original.DeclaringType?.Name}.{original.Name} shape: no enabled check rewritten");
            return result;
        }

        private static bool IsEnabled(Behaviour behaviour) => behaviour.enabled || behaviour is UIComponent component && IsAsleep(component);
    }
}
