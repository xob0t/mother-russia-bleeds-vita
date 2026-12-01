using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Small helper shims shared by MRB's rewriter pass files (bridging MrbRewriter's helpers onto vitakit's
// DowngradeAssemblies / Redirect.cs / Stack.cs).
partial class DowngradeAssemblies
{
    static readonly List<string> report = new List<string>();

    static void Problem(ModuleDefinition module, string text)
    {
        problems.Add(module.Assembly.Name.Name + ": " + text);
    }

    static bool HasParameters(MethodReference method, params string[] types)
    {
        return method.Parameters.Count == types.Length &&
               method.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(types);
    }

    static IEnumerable<MethodDefinition> Bodies(ModuleDefinition module)
    {
        return AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.HasBody);
    }

    static Dictionary<Instruction, Instruction[]> StackProducers(MethodDefinition method)
    {
        return StackProducers(method, null);
    }
}
