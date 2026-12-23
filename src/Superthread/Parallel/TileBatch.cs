using System;
using System.Threading;
using Superthread.Threading;

namespace Superthread.Parallel
{
    // Splits one frame's batch of entities into square map tiles and simulates tiles on several
    // threads. A tile only starts when none of its eight neighbours is running, so any two tiles
    // in flight are at least one tile apart: a vehicle can read and write roads, lanes and grid
    // cells around itself without meeting another thread. Inside a tile, entities keep the game's
    // order. Busy tiles are handed out first so one dense downtown tile does not finish last.
    internal sealed class TileBatch
    {
        // Maps reach ±8640 m (81 tiles); the margin keeps vehicles at the outside connections in range.
        private const float HalfExtent = 9600f;

        private readonly object _claimLock = new object();
        private int _gridSize;
        private float _tileSize;

        private int[] _tileCount = new int[0];
        private int[] _tileStart = new int[0];
        private int[] _tileFill = new int[0];
        private int[] _blocked = new int[0];
        private byte[] _state = new byte[0];

        private int[] _order = new int[0];
        private int[] _orderKey = new int[0];
        private int _orderCount;
        private int _cursor;
        private int _remaining;

        private ushort[] _sorted = new ushort[0];
        private Action<ushort> _simulate;
        private Exception _firstError;
        private int _lockCount;

        public int TileCount => _orderCount;
        public int LockCount => _lockCount;

        public void Configure(float tileSize)
        {
            tileSize = Math.Max(128f, tileSize);
            int grid = (int)Math.Ceiling(2f * HalfExtent / tileSize);
            if (grid == _gridSize && tileSize == _tileSize) return;
            _gridSize = grid;
            _tileSize = tileSize;
            int cells = grid * grid;
            _tileCount = new int[cells];
            _tileStart = new int[cells];
            _tileFill = new int[cells];
            _blocked = new int[cells];
            _state = new byte[cells];
            _order = new int[cells];
            _orderKey = new int[cells];
        }

        public int TileOf(float x, float z)
        {
            int tx = (int)((x + HalfExtent) / _tileSize);
            int tz = (int)((z + HalfExtent) / _tileSize);
            if (tx < 0) tx = 0; else if (tx >= _gridSize) tx = _gridSize - 1;
            if (tz < 0) tz = 0; else if (tz >= _gridSize) tz = _gridSize - 1;
            return tz * _gridSize + tx;
        }

        // ids[i] lies in tiles[i]; both arrays hold count entries in the game's processing order.
        public void Prepare(ushort[] ids, int[] tiles, int count)
        {
            if (_sorted.Length < count) _sorted = new ushort[Math.Max(count, 1024)];
            _orderCount = 0;
            for (int i = 0; i < count; i++)
            {
                int t = tiles[i];
                if (_tileCount[t]++ == 0) _order[_orderCount++] = t;
            }
            for (int k = 0; k < _orderCount; k++) _orderKey[k] = -_tileCount[_order[k]];
            Array.Sort(_orderKey, _order, 0, _orderCount);

            int start = 0;
            for (int k = 0; k < _orderCount; k++)
            {
                int t = _order[k];
                _tileStart[t] = start;
                _tileFill[t] = start;
                start += _tileCount[t];
            }
            for (int i = 0; i < count; i++) _sorted[_tileFill[tiles[i]]++] = ids[i];

            _cursor = 0;
            _remaining = _orderCount;
            _firstError = null;
            _lockCount = 0;
        }

        public void Run(WorkerPool pool, Action<ushort> simulate)
        {
            _simulate = simulate;
            try
            {
                pool.Run(Work);
            }
            finally
            {
                _simulate = null;
                for (int k = 0; k < _orderCount; k++)
                {
                    int t = _order[k];
                    _tileCount[t] = 0;
                    _state[t] = 0;
                }
            }
            if (_firstError != null) throw new Exception("Simulation error in parallel batch", _firstError);
        }

        private void Work()
        {
            WorldLock.EnterParallel();
            try
            {
                while (Thread.VolatileRead(ref _remaining) > 0)
                {
                    int tile = Claim();
                    if (tile < 0)
                    {
                        Thread.SpinWait(30);
                        continue;
                    }
                    try
                    {
                        int end = _tileStart[tile] + _tileCount[tile];
                        for (int k = _tileStart[tile]; k < end; k++)
                        {
                            try
                            {
                                _simulate(_sorted[k]);
                            }
                            catch (Exception e)
                            {
                                Interlocked.CompareExchange(ref _firstError, e, null);
                                // The game logs only the outermost exception, which hides this one.
                                Log.ErrorOnce(e.StackTrace, "Simulation error on a worker thread: " + e);
                            }
                        }
                    }
                    finally
                    {
                        Release(tile);
                    }
                }
            }
            finally
            {
                Interlocked.Add(ref _lockCount, WorldLock.ExitParallel());
            }
        }

        private int Claim()
        {
            lock (_claimLock)
            {
                for (int k = _cursor; k < _orderCount; k++)
                {
                    int t = _order[k];
                    if (_state[t] != 0)
                    {
                        if (k == _cursor) _cursor++;
                        continue;
                    }
                    if (_blocked[t] != 0) continue;
                    _state[t] = 1;
                    Block(t, 1);
                    if (k == _cursor) _cursor++;
                    return t;
                }
                return -1;
            }
        }

        private void Release(int tile)
        {
            lock (_claimLock)
            {
                Block(tile, -1);
                _state[tile] = 2;
                _remaining--;
            }
        }

        private void Block(int tile, int delta)
        {
            int tx = tile % _gridSize;
            int tz = tile / _gridSize;
            for (int z = Math.Max(0, tz - 1); z <= Math.Min(_gridSize - 1, tz + 1); z++)
                for (int x = Math.Max(0, tx - 1); x <= Math.Min(_gridSize - 1, tx + 1); x++)
                    _blocked[z * _gridSize + x] += delta;
        }
    }
}
