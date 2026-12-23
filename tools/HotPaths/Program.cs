using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Regenerates src/Superthread/Parallel/HotMethods.cs from the game's Assembly-CSharp.dll:
// for each AI type the mod runs in parallel, and for the immaterial resource cell update, every method
// their step reaches without passing a lock point.
// usage: dotnet run --project tools/HotPaths -- "<Cities_Data/Managed>" [repo root]
var managed = args[0];
var repo = args.Length > 1 ? args[1] : Directory.GetCurrentDirectory();
var parallelDir = Path.Combine(repo, "src", "Superthread", "Parallel");

var lockSource = File.ReadAllText(Path.Combine(parallelDir, "LockPoints.cs"));
lockSource = lockSource[lockSource.IndexOf("AiMethodNames")..lockSource.IndexOf("s_methods = ")];
var lockNames = Regex.Matches(lockSource, "\"([A-Za-z]+)\"").Select(m => m.Groups[1].Value).ToHashSet();

var policySource = File.ReadAllText(Path.Combine(parallelDir, "SafetyPolicy.cs"));
string[] TypeList(string field)
{
    var start = policySource.IndexOf(field + " =", StringComparison.Ordinal);
    var block = policySource[start..policySource.IndexOf("};", start, StringComparison.Ordinal)];
    return Regex.Matches(block, @"typeof\((\w+)\)").Select(m => m.Groups[1].Value).ToArray();
}

var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(managed);
var game = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "Assembly-CSharp.dll"), new ReaderParameters { AssemblyResolver = resolver });
var types = game.MainModule.GetTypes().ToList();

TypeDefinition? Base(TypeDefinition t)
{
    try { return t.BaseType?.Resolve(); } catch { return null; }
}

bool SameSignature(MethodDefinition a, MethodDefinition b) =>
    a.Parameters.Count == b.Parameters.Count &&
    a.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(b.Parameters.Select(p => p.ParameterType.FullName));

bool DerivesFrom(TypeDefinition t, TypeDefinition ancestor)
{
    for (var c = t; c != null; c = Base(c))
        if (c == ancestor) return true;
    return false;
}

var overrides = new Dictionary<MethodDefinition, List<MethodDefinition>>();
foreach (var t in types)
foreach (var m in t.Methods.Where(m => m.IsVirtual && m.HasBody))
for (var b = Base(t); b != null; b = Base(b))
{
    var baseMethod = b.Methods.FirstOrDefault(x => x.Name == m.Name && x.IsVirtual && SameSignature(x, m));
    if (baseMethod == null) continue;
    if (!overrides.TryGetValue(baseMethod, out var list)) overrides[baseMethod] = list = new();
    list.Add(m);
}

HashSet<string> Reachable(string typeName, string? methodName = null)
{
    var root = game.MainModule.GetType(typeName) ?? throw new Exception("No type " + typeName);
    var queue = new Queue<MethodDefinition>();
    if (methodName != null)
    {
        queue.Enqueue(root.Methods.Single(x => x.Name == methodName));
    }
    else
    {
        for (var c = root; c != null; c = Base(c))
        {
            var step = c.Methods.FirstOrDefault(x => x.Name == "SimulationStep" && x.Parameters.Count == 3 && x.Parameters[2].ParameterType.Name == "Vector3");
            if (step != null) { queue.Enqueue(step); break; }
        }
        // The leader calls the trailer's (and its own) six-argument step.
        foreach (var step in root.Methods.Where(x => x.Name == "SimulationStep" && x.Parameters.Count == 6 && x.HasBody)) queue.Enqueue(step);
    }

    // A virtual call on the type being simulated lands in its most derived override. The only vehicle
    // a pedestrian's step simulates is the bicycle.
    MethodDefinition? MostDerived(MethodDefinition m)
    {
        var self = DerivesFrom(root, m.DeclaringType) ? root : game.MainModule.GetType("BicycleAI");
        if (!m.IsVirtual || !DerivesFrom(self, m.DeclaringType)) return null;
        for (var c = self; c != null; c = Base(c))
        {
            var found = c.Methods.FirstOrDefault(x => x.Name == m.Name && x.HasBody && SameSignature(x, m));
            if (found != null) return found;
            if (c == m.DeclaringType) break;
        }
        return m;
    }

    var visited = new HashSet<MethodDefinition>();
    while (queue.Count > 0)
    {
        var m = queue.Dequeue();
        if (!m.HasBody || !visited.Add(m)) continue;
        foreach (var ins in m.Body.Instructions)
        {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Newobj) continue;
            var reference = (MethodReference)ins.Operand;
            if (reference.DeclaringType.Scope is not ModuleDefinition module || module.Assembly != game) continue;
            MethodDefinition? target;
            try { target = reference.Resolve(); } catch { target = null; }
            if (target == null || lockNames.Contains(target.Name)) continue;
            if (ins.OpCode != OpCodes.Callvirt) { queue.Enqueue(target); continue; }
            var derived = MostDerived(target);
            if (derived != null) { queue.Enqueue(derived); continue; }
            queue.Enqueue(target);
            if (overrides.TryGetValue(target, out var list)) foreach (var o in list) queue.Enqueue(o);
        }
    }
    return visited.Select(m => m.DeclaringType.Name + "::" + m.Name).ToHashSet();
}

SortedSet<string> Union(IEnumerable<string> typeNames) => new(typeNames.SelectMany(t => Reachable(t)), StringComparer.Ordinal);

string Format(string name, SortedSet<string> items)
{
    var text = new StringBuilder($"        public static readonly HashSet<string> {name} = new HashSet<string>\n        {{\n");
    var line = new StringBuilder("           ");
    foreach (var item in items)
    {
        var piece = $" \"{item}\",";
        if (line.Length + piece.Length > 118) { text.Append(line).Append('\n'); line.Clear().Append("           "); }
        line.Append(piece);
    }
    return text.Append(line).Append("\n        };\n").ToString();
}

var vehicles = Union(TypeList("VehicleAIs"));
var citizens = Union(TypeList("CitizenAIs"));
var immaterial = new SortedSet<string>(Reachable("ImmaterialResourceManager", "CalculateLocalResources"), StringComparer.Ordinal);
var output = $@"using System.Collections.Generic;

namespace Superthread.Parallel
{{
    // Generated by tools/HotPaths: every ""Type::Method"" in Assembly-CSharp that the step of an allowed
    // AI type (or the immaterial resource cell update) can reach without passing a lock point. Only
    // patches from unreviewed mods on these methods make the safety policy keep it on the simulation thread.
    internal static class HotMethods
    {{
{Format("Vehicle", vehicles)}
{Format("Citizen", citizens)}
{Format("Immaterial", immaterial)}    }}
}}
";
File.WriteAllText(Path.Combine(parallelDir, "HotMethods.cs"), output.Replace("\r\n", "\n"));
Console.WriteLine($"HotMethods.cs: {vehicles.Count} vehicle, {citizens.Count} citizen and {immaterial.Count} immaterial resource methods");
