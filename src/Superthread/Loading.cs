using System.Runtime.CompilerServices;
using Superthread.Parallel;
using Superthread.Pathfinding;
using Superthread.Rendering;
using Superthread.UI;
using CitiesHarmony.API;
using ICities;

namespace Superthread
{
    public sealed class Loading : LoadingExtensionBase
    {
        // Runs while a city loads, before its vehicles are simulated.
        public override void OnCreated(ILoading loading)
        {
            if (HarmonyHelper.IsHarmonyInstalled) Patcher.PatchTmpe();
        }

        public override void OnLevelLoaded(LoadMode mode)
        {
            if (mode != LoadMode.NewGame && mode != LoadMode.LoadGame && mode != LoadMode.NewGameFromScenario &&
                mode != LoadMode.LoadScenario)
                return;
            StartCity();
        }

        public static void StartCity()
        {
            Engine.Start();
            if (HarmonyHelper.IsHarmonyInstalled) StartRendering();
            else LoadNotice.Show();
        }

        // Without Harmony these classes cannot be loaded, and neither can a method that mentions them.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartRendering()
        {
            PathfindThreads.Apply();
            RenderStage.Start();
            HiddenComponents.Start();
            Overlay.Create();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void StopInterface()
        {
            Overlay.Destroy();
            HiddenComponents.Stop();
        }

        public override void OnLevelUnloading()
        {
            if (HarmonyHelper.IsHarmonyInstalled) StopInterface();
            RenderStage.Stop();
            Engine.Stop();
        }
    }
}
