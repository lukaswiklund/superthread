using System;
using System.Threading;

namespace Superthread.Threading
{
    // One re-entrant lock around every game call that reaches beyond the entity being simulated
    // (creating/releasing objects, linked lists on buildings, transfer offers, money...).
    // Only threads inside a parallel batch take it; everywhere else the game runs exactly as before.
    internal static class WorldLock
    {
        public static readonly object Sync = new object();

        [ThreadStatic] private static bool t_inParallel;
        [ThreadStatic] private static int t_acquired;

        public static bool InParallel => t_inParallel;

        public static void EnterParallel()
        {
            t_inParallel = true;
            t_acquired = 0;
        }

        // Returns how often this thread took the lock since EnterParallel.
        public static int ExitParallel()
        {
            t_inParallel = false;
            return t_acquired;
        }

        public static bool EnterIfParallel()
        {
            if (!t_inParallel) return false;
            Monitor.Enter(Sync);
            t_acquired++;
            return true;
        }

        public static void Exit() => Monitor.Exit(Sync);
    }
}
