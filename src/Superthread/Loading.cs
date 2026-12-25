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
            // Without Harmony these classes cannot be loaded; the notice says that it is missing.
            if (HarmonyHelper.IsHarmonyInstalled)
            {
                PathfindThreads.Apply();
                RenderStage.Start();
                HiddenComponents.Start();
                Overlay.Create();
            }
            else
            {
                LoadNotice.Show();
            }
        }

        public override void OnLevelUnloading()
        {
            if (HarmonyHelper.IsHarmonyInstalled)
            {
                Overlay.Destroy();
                HiddenComponents.Stop();
            }
            RenderStage.Stop();
            Engine.Stop();
        }
    }
}
