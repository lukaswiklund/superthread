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

        // The game reloads the mod when its files change, also with a city open, and then calls only this.
        public override void OnCreated(ILoading loading)
        {
            base.OnCreated(loading);
            if (loading.loadingComplete && loading.currentMode == AppMode.Game && !Engine.Active) StartCity();
        }

        private static void StartCity()
        {
            Engine.Start();
            // Without Harmony these classes cannot be loaded; the notice says that it is missing.
            if (HarmonyHelper.IsHarmonyInstalled)
            {
                PathfindThreads.Apply();
                RenderStage.Start();
                Overlay.Create();
            }
            else
            {
                LoadNotice.Show();
            }
        }

        public override void OnLevelUnloading()
        {
            if (HarmonyHelper.IsHarmonyInstalled) Overlay.Destroy();
            RenderStage.Stop();
            Engine.Stop();
        }
    }
}
