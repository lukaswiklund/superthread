using System;
using System.Collections.Generic;
using ColossalFramework.Plugins;

namespace Superthread
{
    internal static class Compatibility
    {
        // Assembly name -> display name of mods that also run vehicles or citizens on several threads.
        private static readonly Dictionary<string, string> Conflicts = new Dictionary<string, string>
        {
            { "Watki", "Multi-Core Simulation Boost" },
        };

        public static string ConflictingModName
        {
            get
            {
                try
                {
                    foreach (var plugin in PluginManager.instance.GetPluginsInfo())
                    {
                        if (!plugin.isEnabled) continue;
                        foreach (var assembly in plugin.GetAssemblies())
                        {
                            if (Conflicts.TryGetValue(assembly.GetName().Name, out var name)) return name;
                        }
                    }
                }
                catch (Exception e)
                {
                    Log.Exception("Could not check other mods", e);
                }
                return null;
            }
        }
    }
}
