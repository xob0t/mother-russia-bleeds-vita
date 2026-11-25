using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

// Renames the game assemblies whose names Unity reserves for a project's own scripts
// (Assembly-CSharp, Assembly-CSharp-firstpass, ...), so the 5.3 editor takes them as plugins, and
// points every reference to them at the new names. Nothing else changes.
//
// Usage: RenameAssemblies <input dir> <output dir> <Old=New,...> <name,...> <reference dir>...
// The fourth argument lists the assemblies (file names without .dll) to write; each is read from the
// input folder and written under its new name if it has one.
static class RenameAssemblies
{
    static Dictionary<string, string> renames;

    class Resolver : DefaultAssemblyResolver
    {
        public override AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            string original = renames.Where(p => p.Value == name.Name).Select(p => p.Key).FirstOrDefault();
            return base.Resolve(original == null ? name : new AssemblyNameReference(original, name.Version));
        }
    }

    static int Main(string[] args)
    {
        string input = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
        renames = args[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
        string[] names = args[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        var resolver = new Resolver();
        resolver.AddSearchDirectory(input);
        foreach (string dir in args.Skip(4)) resolver.AddSearchDirectory(dir);
        Directory.CreateDirectory(output);
        int failures = 0;
        foreach (string name in names)
        {
            string file = Path.Combine(input, name + ".dll");
            var assembly = AssemblyDefinition.ReadAssembly(file, new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Immediate });
            ModuleDefinition module = assembly.MainModule;
            string newName;
            bool renamedSelf = renames.TryGetValue(assembly.Name.Name, out newName);
            if (renamedSelf)
            {
                assembly.Name.Name = newName;
                module.Name = newName + ".dll";
            }
            int references = 0, attributes = 0;
            foreach (AssemblyNameReference reference in module.AssemblyReferences)
                if (renames.TryGetValue(reference.Name, out newName)) { reference.Name = newName; references++; }
            // Attribute arguments that are types (typeof) name their assembly in the attribute's blob.
            foreach (ICustomAttributeProvider provider in Providers(module))
                foreach (CustomAttribute attribute in provider.CustomAttributes)
                {
                    if (!attribute.HasConstructorArguments && !attribute.HasFields && !attribute.HasProperties) continue;
                    foreach (CustomAttributeArgument argument in attribute.ConstructorArguments
                                 .Concat(attribute.Fields.Select(f => f.Argument)).Concat(attribute.Properties.Select(p => p.Argument)))
                        attributes += Retarget(module, argument.Value as TypeReference);
                }
            string destination = Path.Combine(output, assembly.Name.Name + ".dll");
            if (!renamedSelf && references == 0 && attributes == 0)
            {
                // Nothing to rename (Rewired_Core, obfuscated): the original bytes, not Cecil's rewrite.
                File.Copy(file, destination, true);
                Console.WriteLine(name + ".dll copied unchanged");
                continue;
            }
            try
            {
                assembly.Write(destination);
                Console.WriteLine(name + ".dll -> " + Path.GetFileName(destination) + ": " + references + " references, " + attributes + " attribute types renamed");
            }
            catch (Exception e)
            {
                Console.WriteLine("FAILED " + name + ": " + e);
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    static int Retarget(ModuleDefinition module, TypeReference type)
    {
        if (type == null) return 0;
        while (type is TypeSpecification) type = ((TypeSpecification)type).ElementType;
        TypeReference top = type;
        while (top.DeclaringType != null) top = top.DeclaringType;
        var scope = top.Scope as AssemblyNameReference;
        string renamed;
        if (scope == null || !renames.TryGetValue(scope.Name, out renamed)) return 0;
        AssemblyNameReference reference = module.AssemblyReferences.FirstOrDefault(r => r.Name == renamed);
        if (reference == null)
        {
            reference = new AssemblyNameReference(renamed, scope.Version);
            module.AssemblyReferences.Add(reference);
        }
        top.Scope = reference;
        return 1;
    }

    static IEnumerable<ICustomAttributeProvider> Providers(ModuleDefinition module)
    {
        yield return module.Assembly;
        yield return module;
        foreach (TypeDefinition type in All(module.Types))
        {
            yield return type;
            foreach (var m in type.Methods) { yield return m; foreach (var p in m.Parameters) yield return p; yield return m.MethodReturnType; }
            foreach (var f in type.Fields) yield return f;
            foreach (var p in type.Properties) yield return p;
            foreach (var e in type.Events) yield return e;
            foreach (var g in type.GenericParameters) yield return g;
        }
    }

    static IEnumerable<TypeDefinition> All(IEnumerable<TypeDefinition> types)
    {
        foreach (TypeDefinition type in types)
        {
            yield return type;
            foreach (TypeDefinition nested in All(type.NestedTypes)) yield return nested;
        }
    }
}
