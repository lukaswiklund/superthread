using System;
using System.Threading;
using CitiesHarmony.API;
using Superthread.Threading;

namespace Superthread.Parallel
{
    internal static class Engine
    {
        private static volatile bool s_active;
        private static volatile bool s_inBatch;

        public static WorkerPool Pool { get; private set; }

        // True only in a loaded city with the deferral patches installed; stages check it each frame.
        public static bool Active => s_active;

        public static bool InBatch
        {
            get => s_inBatch;
            set => s_inBatch = value;
        }

        // Runs everything the vanilla way without tearing the pool down; the A/B benchmark flips it.
        public static volatile bool Bypass;

        public static string DisabledReason { get; private set; } = "No city loaded";

        public static void Start()
        {
            Stop();
            if (!HarmonyHelper.IsHarmonyInstalled)
            {
                DisabledReason = "the Harmony mod, which it needs, is not installed or not enabled";
                return;
            }
            if (!Patcher.DeferralInstalled)
            {
                DisabledReason = "its simulation loop patches could not be installed (see output_log.txt)";
                return;
            }
            if (Compatibility.ConflictingModName != null)
            {
                DisabledReason = Compatibility.ConflictingModName + " is enabled and already runs the simulation on several threads";
                Log.Warning(DisabledReason + "; parallel simulation stays off.");
                return;
            }
            int workers = Settings.Current.ResolveWorkerThreads();
            // Below the main thread, so frame rendering wins when cores are contested.
            Pool = new WorkerPool(workers, "Superthread worker", ThreadPriority.BelowNormal, spinIterations: 1000);
            SafetyPolicy.Evaluate();
            ImmaterialStage.Reset();
            s_active = true;
            DisabledReason = null;
            Log.Info($"Parallel simulation on: {workers} worker threads + simulation thread, tiles of {Settings.Current.TileSize} m");
        }

        public static void Stop()
        {
            s_active = false;
            Thread.MemoryBarrier();
            // Let a batch that already started finish before its threads go away.
            for (int i = 0; i < 2000 && s_inBatch; i++) Thread.Sleep(1);
            Pool?.Dispose();
            Pool = null;
            DisabledReason = "No city loaded";
        }

        public static void Restart()
        {
            if (Pool == null && DisabledReason == "No city loaded") return;
            Start();
        }
    }
}
