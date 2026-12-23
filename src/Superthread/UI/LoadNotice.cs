using System;
using System.Linq;
using Superthread.Parallel;
using ColossalFramework.UI;

namespace Superthread.UI
{
    // Tells the player right after loading a city when the mod cannot do (all of) its work, and why.
    internal static class LoadNotice
    {
        private const int MaxReasons = 8;

        public static void Show()
        {
            string message = Describe();
            if (message == null) return;
            try
            {
                UIView.library.ShowModal<ExceptionPanel>("ExceptionPanel").SetMessage("Superthread", message, false);
            }
            catch (Exception e)
            {
                Log.Exception("Could not show the load message", e);
            }
        }

        private static string Describe()
        {
            if (!Engine.Active)
                return $"Parallel simulation is off because {Engine.DisabledReason}.\n\n" +
                       "Vehicles, pedestrians and land value are simulated as without Superthread.";

            var kept = SafetyPolicy.Current.Reasons.Where(r => !r.StartsWith(SafetyPolicy.TrustedBySetting, StringComparison.Ordinal)).ToList();
            if (kept.Count == 0) return null;
            string list = string.Join("\n", kept.Take(MaxReasons).Select(r => "- " + r).ToArray());
            if (kept.Count > MaxReasons) list += $"\n- ... {kept.Count - MaxReasons} more in output_log.txt";
            return "Some of the simulation stays on one thread, because mods that were not reviewed for running in parallel patch it:\n\n" +
                   list + "\n\n" +
                   "The rest runs in parallel. The option \"Also run AI types that unknown mods patch in parallel\" runs these in parallel too, at the risk of glitches.";
        }
    }
}
