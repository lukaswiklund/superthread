using Superthread.Parallel;
using Superthread.Pathfinding;
using Superthread.Rendering;
using Superthread.UI;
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
            PathfindThreads.Apply();
            Engine.Start();
            RenderStage.Start();
            Overlay.Create();
            LoadNotice.Show();
        }

        public override void OnLevelUnloading()
        {
            Overlay.Destroy();
            RenderStage.Stop();
            Engine.Stop();
        }
    }
}
