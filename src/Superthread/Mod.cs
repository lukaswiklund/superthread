using System;
using System.Runtime.CompilerServices;
using CitiesHarmony.API;
using Superthread.Parallel;
using Superthread.Pathfinding;
using Superthread.Rendering;
using Superthread.UI;
using ColossalFramework;
using ICities;

namespace Superthread
{
    public sealed class Mod : IUserMod
    {
        private static readonly string[] WorkerOptions = { "Automatic", "1", "2", "3", "4", "5", "6", "7", "8", "10", "12", "15" };
        private static readonly int[] WorkerValues = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 12, 15 };
        private static readonly string[] TileOptions = { "256 m", "384 m", "512 m (default)", "768 m", "1024 m" };
        private static readonly int[] TileValues = { 256, 384, 512, 768, 1024 };
        private static readonly string[] PathfindOptions = { "Leave as is", "Automatic", "4", "6", "8", "10", "12", "16" };
        private static readonly int[] PathfindValues = { -1, 0, 4, 6, 8, 10, 12, 16 };
        private static readonly string[] SpeedOptions =
        {
            "3x speed 1 (up to 180 frames/s, higher FPS)",
            "4x speed 1 (game default, up to 240 frames/s)",
            "6x speed 1 (up to 360 frames/s, if the CPU keeps up)",
            "8x speed 1 (up to 480 frames/s, if the CPU keeps up)",
        };
        private static readonly int[] SpeedValues = { 3, 4, 6, 8 };
        private static readonly string[] ThrottleOptions =
        {
            "Vanilla (simulation waits for pathfinding)",
            "Balanced (waits only when far behind)",
            "Off (never waits)",
        };

        public string Name => "Superthread";

        public string Description => "Runs vehicles and pedestrians on all CPU cores, removes pathfinding stalls and raises the frame rate";

        public void OnEnabled()
        {
            Settings.Load();
            HarmonyHelper.DoOnHarmonyReady(() =>
            {
                try
                {
                    Patcher.PatchAll();
                }
                catch (Exception e)
                {
                    Log.Exception("Patching failed; the mod stays inactive", e);
                    Patcher.UnpatchAll();
                }
                // The game reloads the mod when its files change, also with a city open.
                if (Singleton<LoadingManager>.exists && Singleton<LoadingManager>.instance.m_loadingComplete &&
                    Singleton<ToolManager>.instance.m_properties.m_mode == ItemClass.Availability.Game)
                {
                    Patcher.PatchTmpe();
                    Loading.StartCity();
                }
            });
        }

        public void OnDisabled()
        {
            RenderStage.Stop();
            Engine.Stop();
            if (!HarmonyHelper.IsHarmonyInstalled) return;
            Loading.StopInterface();
            Patcher.UnpatchAll();
        }

        public void OnSettingsUI(UIHelperBase helper)
        {
            var s = Settings.Current;
            var parallel = helper.AddGroup("Parallel simulation (statistics: Ctrl+Alt+P in game)");
            parallel.AddCheckbox("Simulate vehicles on all cores", s.ParallelVehicles, value => Change(() => s.ParallelVehicles = value));
            parallel.AddCheckbox("Simulate pedestrians and cyclists on all cores", s.ParallelCitizens, value => Change(() => s.ParallelCitizens = value));
            parallel.AddCheckbox("Calculate land value and service coverage on all cores", s.ParallelImmaterial, value => Change(() => s.ParallelImmaterial = value));
            parallel.AddDropdown("Worker threads", WorkerOptions, Math.Max(0, Array.IndexOf(WorkerValues, s.WorkerThreads)),
                index => Change(() => s.WorkerThreads = WorkerValues[index], restart: true));
            parallel.AddDropdown("Tile size (larger is safer, smaller spreads work better)", TileOptions,
                Math.Max(0, Array.IndexOf(TileValues, s.TileSize)), index => Change(() => s.TileSize = TileValues[index]));
            parallel.AddDropdown("Speed 3 runs at", SpeedOptions, Math.Max(0, Array.IndexOf(SpeedValues, s.FastestSpeedFrames)),
                index => Change(() => s.FastestSpeedFrames = SpeedValues[index]));
            parallel.AddCheckbox("Also run AI types that unknown mods patch in parallel (may cause glitches)", s.TrustUnknownPatches,
                value => Change(() => s.TrustUnknownPatches = value, reevaluate: true));

            var rendering = helper.AddGroup("Rendering");
            rendering.AddCheckbox("Faster rendering (vehicles, buildings and roads on more cores, fewer interface rebuilds)", s.FastRendering,
                value => Change(() => s.FastRendering = value));
            rendering.AddCheckbox("Turn off hidden buttons and panels until they are shown (FPS Booster already does this)", s.SleepingInterface, value =>
            {
                Change(() => s.SleepingInterface = value);
                if (HarmonyHelper.IsHarmonyInstalled) ApplyHidden();
            });

            var pathfinding = helper.AddGroup("Pathfinding");
            pathfinding.AddDropdown("Pathfinding threads (more apply right away; fewer after a restart)", PathfindOptions,
                Math.Max(0, Array.IndexOf(PathfindValues, s.PathfindThreads)), index =>
                {
                    Change(() => s.PathfindThreads = PathfindValues[index]);
                    if (HarmonyHelper.IsHarmonyInstalled && Singleton<LoadingManager>.instance.m_loadingComplete) PathfindThreads.Apply();
                });
            pathfinding.AddDropdown("When pathfinding falls behind", ThrottleOptions, (int)s.PathfindThrottle,
                index => Change(() => s.PathfindThrottle = (PathfindThrottle)index));
        }

        // Cannot be compiled without Harmony, like Loading.StartRendering.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyHidden() => HiddenComponents.Apply();

        private static void Change(Action apply, bool restart = false, bool reevaluate = false)
        {
            apply();
            Settings.Save();
            if (restart) Engine.Restart();
            else if (reevaluate && Engine.Active) SafetyPolicy.Evaluate();
        }
    }
}
