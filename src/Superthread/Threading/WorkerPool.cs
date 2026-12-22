using System;
using System.Threading;

namespace Superthread.Threading
{
    // Fork-join pool owned by one thread. Every worker and, from Finish(), the owner run the same
    // job; the job itself pulls work items until none are left.
    internal sealed class WorkerPool : IDisposable
    {
        private readonly Thread[] _threads;
        private readonly int _spinIterations;
        private readonly object _gate = new object();
        private int _generation;
        private int _running;
        private volatile bool _stopping;
        private Action _job;
        private Exception _failure;

        public int Count => _threads.Length;

        // Workers spin for spinIterations after a job before sleeping, which pays off when jobs follow
        // each other closely: waking a sleeping thread costs tens of microseconds.
        public WorkerPool(int count, string name, ThreadPriority priority, int spinIterations)
        {
            _spinIterations = spinIterations;
            _threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                var thread = new Thread(Loop)
                {
                    Name = name + " " + (i + 1),
                    IsBackground = true,
                    Priority = priority,
                };
                _threads[i] = thread;
                thread.Start();
            }
        }

        public void Run(Action job)
        {
            Start(job);
            Finish();
        }

        public void Start(Action job)
        {
            _job = job;
            _failure = null;
            Interlocked.Exchange(ref _running, _threads.Length);
            lock (_gate)
            {
                _generation++;
                Monitor.PulseAll(_gate);
            }
        }

        public void Finish()
        {
            Exception own = null;
            try
            {
                _job();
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
            if (failure != null) throw new Exception("Parallel job failed", failure);
        }

        private void Loop()
        {
            int seen = 0;
            while (true)
            {
                int spins = 0;
                while (Thread.VolatileRead(ref _generation) == seen && !_stopping)
                {
                    if (++spins < _spinIterations)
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
