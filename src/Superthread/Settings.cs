using System;
using System.IO;
using System.Xml.Serialization;
using ColossalFramework.IO;

namespace Superthread
{
    public enum PathfindThrottle
    {
        Vanilla = 0,
        Balanced = 1,
        Off = 2,
    }

    public sealed class Settings
    {
        public bool ParallelVehicles = true;
        public bool ParallelCitizens = true;
        public bool ParallelImmaterial = true;

        // 0 = automatic (logical cores / 4 - 1)
        public int WorkerThreads = 0;

        // Metres. Tiles that run at the same time are at least one tile apart, so this must stay larger
        // than how far one vehicle or pedestrian step reads and writes around itself.
        public int TileSize = 512;

        // 0 = automatic, -1 = leave the game's (or TM:PE's) count alone
        public int PathfindThreads = 0;

        public PathfindThrottle PathfindThrottle = PathfindThrottle.Balanced;

        // Simulation frames per 60 Hz tick at speed 3; the game uses 4 (240 frames/s). Every simulated
        // frame also costs the main thread some work, so fewer frames mean higher rendering FPS.
        public int FastestSpeedFrames = 4;

        // Run AI types in parallel even when a mod we have not audited patches their hot methods.
        public bool TrustUnknownPatches = false;

        public static Settings Current { get; private set; } = new Settings();

        private static string FilePath => Path.Combine(DataLocation.localApplicationData, "Superthread.xml");

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    using (var stream = File.OpenRead(FilePath))
                        Current = (Settings)new XmlSerializer(typeof(Settings)).Deserialize(stream);
                }
            }
            catch (Exception e)
            {
                Log.Error("Could not read settings, using defaults: " + e.Message);
                Current = new Settings();
            }
        }

        public static void Save()
        {
            try
            {
                using (var stream = File.Create(FilePath))
                    new XmlSerializer(typeof(Settings)).Serialize(stream, Current);
            }
            catch (Exception e)
            {
                Log.Error("Could not save settings: " + e.Message);
            }
        }

        public int ResolveWorkerThreads()
        {
            if (WorkerThreads > 0) return Math.Min(WorkerThreads, 31);
            // Measured on 8 cores / 16 threads (Springvalley, 138k): 3 workers already reach the speed-3 cap
            // of 240 simulation frames/s and cost ~1% rendering FPS, while 7 workers cost far more because
            // they compete with the main thread for cores. More workers only pay off in much bigger cities.
            int logical = UnityEngine.SystemInfo.processorCount;
            return Math.Max(1, Math.Min(15, logical / 4 - 1));
        }

        public int ResolvePathfindThreads(int current)
        {
            if (PathfindThreads < 0) return current;
            if (PathfindThreads > 0) return Math.Min(PathfindThreads, 32);
            int logical = UnityEngine.SystemInfo.processorCount;
            return Math.Max(current, Math.Min(16, logical / 2));
        }
    }
}
