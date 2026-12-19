using System;
using System.Diagnostics;
using System.Threading;
using ColossalFramework;
using UnityEngine;

namespace Superthread.Parallel
{
    // Collects the entities a manager's SimulationStepImpl would simulate this frame (the transpiled
    // loop calls Defer instead of the AI) and simulates them when the loop is done: parallel-safe
    // ones tile by tile on the worker pool, the rest one by one in the game's order afterwards.
    internal abstract class EntityStage
    {
        // Below this many parallel-safe entities the fork/join costs more than it saves.
        private const int MinParallelBatch = 128;

        private ushort[] _ids = new ushort[4096];
        private int _count;
        private ushort[] _parallelIds = new ushort[4096];
        private int[] _parallelTiles = new int[4096];
        private ushort[] _serialIds = new ushort[4096];
        private bool _collecting;

        protected Vector3 LodRefPos;
        protected readonly TileBatch Batch = new TileBatch();
        private readonly Action<ushort> _simulate;
        private readonly Stopwatch _watch = new Stopwatch();

        public readonly StageStats Stats = new StageStats();

        protected EntityStage()
        {
            _simulate = Simulate;
        }

        public bool Collecting => _collecting;

        protected abstract bool StageEnabled { get; }

        public void Begin()
        {
            _count = 0;
            _collecting = Engine.Active && !Engine.Bypass && StageEnabled;
        }

        protected void Add(ushort id, Vector3 lodRefPos)
        {
            if (_count == _ids.Length) Grow(ref _ids);
            _ids[_count++] = id;
            LodRefPos = lodRefPos;
        }

        public void Flush()
        {
            if (!_collecting) return;
            _collecting = false;
            int count = _count;
            _count = 0;
            if (count == 0) return;

            _watch.Reset();
            _watch.Start();
            var policy = SafetyPolicy.Current;
            Batch.Configure(Settings.Current.TileSize);
            if (_parallelIds.Length < count)
            {
                _parallelIds = new ushort[_ids.Length];
                _parallelTiles = new int[_ids.Length];
                _serialIds = new ushort[_ids.Length];
            }

            int parallel = 0, serial = 0;
            for (int i = 0; i < count; i++)
            {
                ushort id = _ids[i];
                if (TryLocate(id, policy, out var position))
                {
                    _parallelIds[parallel] = id;
                    _parallelTiles[parallel++] = Batch.TileOf(position.x, position.z);
                }
                else
                {
                    _serialIds[serial++] = id;
                }
            }

            Exception error = null;
            int tiles = 0, locks = 0;
            // Engine.Stop waits while InBatch is set, so publish it before looking at the pool.
            Engine.InBatch = true;
            Thread.MemoryBarrier();
            var pool = Engine.Active ? Engine.Pool : null;
            if (parallel >= MinParallelBatch && pool != null)
            {
                Batch.Prepare(_parallelIds, _parallelTiles, parallel);
                tiles = Batch.TileCount;
                try
                {
                    Batch.Run(pool, _simulate);
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    Engine.InBatch = false;
                }
                locks = Batch.LockCount;
            }
            else
            {
                Engine.InBatch = false;
                // Too few to be worth it: keep the original order across all of them.
                for (int i = 0; i < count; i++) Simulate(_ids[i]);
                serial = 0;
                parallel = 0;
            }

            for (int i = 0; i < serial; i++) Simulate(_serialIds[i]);

            _watch.Stop();
            Stats.Record(count, parallel, tiles, locks, _watch.ElapsedTicks);
            if (error != null) throw error;
        }

        // False sends the entity to the one-by-one pass after the parallel tiles.
        protected abstract bool TryLocate(ushort id, SafetyPolicy.Snapshot policy, out Vector3 position);

        protected abstract void Simulate(ushort id);

        private static void Grow(ref ushort[] array)
        {
            var bigger = new ushort[array.Length * 2];
            Array.Copy(array, bigger, array.Length);
            array = bigger;
        }

        // Per-AI-type answers cached by prefab index; rebuilt when the policy snapshot changes.
        protected sealed class PrefabCache
        {
            private sbyte[] _safe = new sbyte[0];
            private int _version = -1;

            public bool IsSafe(PrefabInfo info, Type aiType, bool extraCondition, SafetyPolicy.Snapshot policy, System.Collections.Generic.HashSet<Type> allowed)
            {
                if (policy.Version != _version)
                {
                    Array.Clear(_safe, 0, _safe.Length);
                    _version = policy.Version;
                }
                int index = info.m_prefabDataIndex;
                if (index < 0) return false;
                if (index >= _safe.Length)
                {
                    var bigger = new sbyte[Math.Max(index + 1, _safe.Length * 2)];
                    Array.Copy(_safe, bigger, _safe.Length);
                    _safe = bigger;
                }
                sbyte cached = _safe[index];
                if (cached == 0)
                {
                    cached = (sbyte)(extraCondition && aiType != null && allowed.Contains(aiType) ? 1 : -1);
                    _safe[index] = cached;
                }
                return cached > 0;
            }
        }
    }

    internal sealed class VehicleStage : EntityStage
    {
        public static readonly VehicleStage Instance = new VehicleStage();
        private readonly PrefabCache _cache = new PrefabCache();

        protected override bool StageEnabled => Settings.Current.ParallelVehicles;

        // Replaces the VehicleAI.SimulationStep call in VehicleManager.SimulationStepImpl's main loop.
        public static void Defer(VehicleAI ai, ushort vehicleID, ref Vehicle data, Vector3 physicsLodRefPos)
        {
            var stage = Instance;
            if (stage.Collecting) stage.Add(vehicleID, physicsLodRefPos);
            else ai.SimulationStep(vehicleID, ref data, physicsLodRefPos);
        }

        protected override bool TryLocate(ushort id, SafetyPolicy.Snapshot policy, out Vector3 position)
        {
            ref Vehicle v = ref Singleton<VehicleManager>.instance.m_vehicles.m_buffer[id];
            position = default;
            var info = v.Info;
            if ((object)info == null || (v.m_flags & Vehicle.Flags.Created) == 0) return false;
            var ai = info.m_vehicleAI;
            // Large vehicles live in the 320 m grid and look much further ahead than a tile.
            if (!_cache.IsSafe(info, ai?.GetType(), !info.m_isLargeVehicle, policy, policy.VehicleAIs)) return false;
            if (v.m_trailingVehicle != 0 && !TrailersSafe(v.m_trailingVehicle, policy)) return false;
            position = v.GetLastFramePosition();
            return true;
        }

        // The leader simulates its trailers, so a modded trailer AI would otherwise run unchecked.
        private static bool TrailersSafe(ushort trailer, SafetyPolicy.Snapshot policy)
        {
            var buffer = Singleton<VehicleManager>.instance.m_vehicles.m_buffer;
            for (int guard = 0; trailer != 0 && guard < 64; guard++)
            {
                var type = buffer[trailer].Info?.m_vehicleAI?.GetType();
                if (type == null || !policy.VehicleAIs.Contains(type)) return false;
                trailer = buffer[trailer].m_trailingVehicle;
            }
            return true;
        }

        protected override void Simulate(ushort id)
        {
            ref Vehicle v = ref Singleton<VehicleManager>.instance.m_vehicles.m_buffer[id];
            // Another entity may have released this one since the loop queued it.
            if ((v.m_flags & Vehicle.Flags.Created) == 0 || v.m_leadingVehicle != 0) return;
            var info = v.Info;
            if ((object)info == null) return;
            info.m_vehicleAI.SimulationStep(id, ref v, LodRefPos);
        }
    }

    internal sealed class CitizenInstanceStage : EntityStage
    {
        public static readonly CitizenInstanceStage Instance = new CitizenInstanceStage();
        private readonly PrefabCache _cache = new PrefabCache();

        protected override bool StageEnabled => Settings.Current.ParallelCitizens;

        // Replaces the CitizenAI.SimulationStep call in CitizenManager.SimulationStepImpl's instance loop.
        public static void Defer(CitizenAI ai, ushort instanceID, ref CitizenInstance data, Vector3 physicsLodRefPos)
        {
            var stage = Instance;
            if (stage.Collecting) stage.Add(instanceID, physicsLodRefPos);
            else ai.SimulationStep(instanceID, ref data, physicsLodRefPos);
        }

        protected override bool TryLocate(ushort id, SafetyPolicy.Snapshot policy, out Vector3 position)
        {
            ref CitizenInstance c = ref Singleton<CitizenManager>.instance.m_instances.m_buffer[id];
            position = default;
            var info = c.Info;
            if ((object)info == null || (c.m_flags & CitizenInstance.Flags.Created) == 0) return false;
            if (!_cache.IsSafe(info, info.m_citizenAI?.GetType(), true, policy, policy.CitizenAIs)) return false;
            position = c.GetLastFramePosition();
            return true;
        }

        protected override void Simulate(ushort id)
        {
            ref CitizenInstance c = ref Singleton<CitizenManager>.instance.m_instances.m_buffer[id];
            if ((c.m_flags & CitizenInstance.Flags.Created) == 0) return;
            var info = c.Info;
            if ((object)info == null) return;
            info.m_citizenAI.SimulationStep(id, ref c, LodRefPos);
        }
    }

    internal sealed class StageStats
    {
        // Written by the simulation thread, read by the overlay; torn reads only affect the display.
        public int Entities;
        public int Parallel;
        public int Tiles;
        public int Locks;
        public double AverageMs;
        private double _accumulatedMs;
        private int _frames;

        public void Record(int entities, int parallel, int tiles, int locks, long ticks)
        {
            Entities = entities;
            Parallel = parallel;
            Tiles = tiles;
            Locks = locks;
            _accumulatedMs += ticks * 1000.0 / Stopwatch.Frequency;
            if (++_frames == 64)
            {
                AverageMs = _accumulatedMs / _frames;
                _accumulatedMs = 0;
                _frames = 0;
            }
        }
    }
}
