using System;
using System.Threading;

namespace Superthread.Threading
{
    // Fork-join pool for the simulation thread. Run() hands the same job to every worker and
    // to the calling thread; the job itself pulls work items until none are left.
    internal sealed class WorkerPool : IDisposable
    {
        // Workers spin this long after a job before sleeping: the next batch usually follows within
        // the same simulation frame, and waking a sleeping thread costs tens of microseconds.
        private const int SpinIterations = 1000;

        private readonly Thread[] _threads;
        private readonly object _gate = new object();
        private int _generation;
        private int _running;
        private volatile bool _stopping;
        private Action _job;
        private Exception _failure;

        public int Count => _threads.Length;

        public WorkerPool(int count)
        {
            _threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                var thread = new Thread(Loop)
                {
                    Name = "Superthread worker " + (i + 1),
                    IsBackground = true,
                    // Below the main thread, so frame rendering wins when cores are contested.
                    Priority = ThreadPriority.BelowNormal,
                };
                _threads[i] = thread;
                thread.Start();
            }
        }

        public void Run(Action job)
        {
            _job = job;
            _failure = null;
            Interlocked.Exchange(ref _running, _threads.Length);
            lock (_gate)
            {
                _generation++;
                Monitor.PulseAll(_gate);
            }

            Exception own = null;
            try
            {
                job();
            }
            catch (Exception e)
            {
                own = e;
            }

            int spins = 0;
            while (Thread.VolatileRead(ref _running) != 0)
            {
                if (++spins < 64) Thread.SpinWait(20);
                else Thread.Sleep(0);
            }
            _job = null;

            var failure = own ?? _failure;
            if (failure != null) throw new Exception("Parallel simulation job failed", failure);
        }

        private void Loop()
        {
            int seen = 0;
            while (true)
            {
                int spins = 0;
                while (Thread.VolatileRead(ref _generation) == seen && !_stopping)
                {
                    if (++spins < SpinIterations)
                    {
                        Thread.SpinWait(20);
                        continue;
                    }
                    lock (_gate)
                    {
                        while (_generation == seen && !_stopping) Monitor.Wait(_gate, 100);
                    }
                }
                if (_stopping) return;
                seen = Thread.VolatileRead(ref _generation);
                try
                {
                    _job?.Invoke();
                }
                catch (Exception e)
                {
                    _failure = e;
                }
                Interlocked.Decrement(ref _running);
            }
        }

        public void Dispose()
        {
            _stopping = true;
            lock (_gate) Monitor.PulseAll(_gate);
            foreach (var thread in _threads) thread.Join(500);
        }
    }
}
