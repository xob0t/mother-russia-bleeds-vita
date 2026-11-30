using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Patches Mother Russia Bleeds' own assemblies for the PS Vita player of the same Unity version (5.3.6p5): no
// API retargeting, only platform fixes, each a pass in Passes.cs that sends a game call through a MrbCompat
// rule (tools/compat). tools/rewrite.py compiles and runs it.
//
// Usage: MrbRewriter <input Managed dir> <output dir> <MrbCompat.dll> <assemblies> <verify dirs>
//   <assemblies>   comma-separated Name or Name=NewName: the assemblies to write, and their new names
//                  (Unity reserves Assembly-CSharp*; see tools/rewriter/assembly_names.py)
//   <verify dirs>  semicolon-separated folders whose assemblies the PS Vita build links against (the PS Vita
//                  player's UnityEngine, uGUI, the Mono 2.0 class libraries)
//
// Exit codes: 0; 2 bad arguments; 3 UNRESOLVED (a reference the PS Vita build can't link, a pass that
// failed, a broken stack); 4 NO MATCH (a rule that changed nothing in any assembly: the game no longer has
// what the rule expects).
//
// Files: MrbRewriter.cs (Main, Verify, counting), Passes.cs (the passes), Il.cs (IL helpers), Stack.cs (the
// stack check), all one partial class.
partial class MrbRewriter
{
    // Which assembly a pass runs on, by its original name.
    class Pass
    {
        public readonly string Group, Assembly;
        public readonly Func<ModuleDefinition, int> Run;

        public Pass(string group, string assembly, Func<ModuleDefinition, int> run)
        {
            Group = group;
            Assembly = assembly;
            Run = run;
        }

        public string Name { get { return Run.Method.Name; } }
    }

    const string Game = "Assembly-CSharp", Firstpass = "Assembly-CSharp-firstpass", Rewired = "Rewired_Core", Any = "*";

    // In the order they run. Each returns the sites it changed; one that changes nothing in any assembly
    // fails the run (NO MATCH).
    static readonly Pass[] Passes =
    {
        new Pass("rewired", Game, PatchRewiredPlatform),
        new Pass("rewired", Rewired, SkipEmptyJoystickAxes),
        new Pass("rewired", Rewired, SkipUnityMouse),
        new Pass("steam", Firstpass, StubSteamworks),
        new Pass("steam", Game, GateSteamLibrary),
        new Pass("saves", Game, RouteSaveFiles),
        new Pass("platform", Game, RouteScreenMode),
        new Pass("platform", Game, ReplaceMovieTexture),
        new Pass("platform", Game, PatchFlashCapture),
        new Pass("guards", Game, GuardGameNulls),
        new Pass("characters", Game, LoadCharactersOnDemand),
        new Pass("prompts", Game, PatchPromptCategory),
        new Pass("prompts", Game, PatchPromptNames),
        new Pass("touch", Game, PatchTouchZones),
        new Pass("menus", Game, PatchMenus),
        new Pass("memory", Game, AddFmvTransfer),  // VitaMemoryPasses.cs
        new Pass("perf", Game, HookGcPoints),  // PerfPasses.cs (docs/perf.md)
        new Pass("perf", Game, HookParticleCheck),
        new Pass("perf", Game, HookDecorCheck),
        new Pass("perf", Rewired, SkipRewiredFrame),
        new Pass("perf", Game, AnswerRewiredDirect),
        new Pass("perf", Game, HookEngineLookups),
        new Pass("perf", Game, HookMenuAnimators),
        new Pass("perf", Game, HookAchievementPages),
        new Pass("perf", Any, HookSpawns),
        new Pass("perf", Game, HookCorpseRest),
        new Pass("gpu", Game, HookPerfGpuInstall),  // PerfGpuPasses.cs (docs/gpu.md)
        new Pass("gpu", Game, HookHealPulse),  // PerfGpuPasses.cs (PerfGpuHeal, docs/perf.md)
        new Pass("gpu", Game, PinLensBlurPass),  // PerfGpuPasses.cs (PerfGpuBerserk: the game's lens blur draws pass 0 only)
        new Pass("perf", Any, HookLoad),  // PerfLoadPasses.cs (docs/loading.md)
        new Pass("physics", Game, HookPerfPhysicsInstall),  // PerfPhysicsPasses.cs (docs/physics.md)
        new Pass("physics", Game, HookCharacterFixedUpdate),
        new Pass("physics", Game, HookCharacterLateUpdate),
        new Pass("physics", Game, HookEnemyUpdate),
        new Pass("physics", Game, ScaleStepDelta),
        new Pass("script", Game, HookPerfScriptInstall),  // PerfScriptPasses.cs (docs/script.md)
        new Pass("script", Game, HookOffscreenDecor),
        new Pass("crowd", Game, HookPerfCrowdInstall),  // PerfCrowdPasses.cs (docs/perf.md, Crowds)
        new Pass("crowd", Game, HookAnimatorNames),
        new Pass("crowd", Game, HookWeaponRest),  // after HookCharacterLateUpdate (ShadowMaker.MrbSprite)
        new Pass("crowd", Game, HookSameTransformWrites),
        new Pass("crowd", Game, HookSecurityCasts),
        new Pass("crowd", Game, HookWallCasts),  // after HookSecurityCasts (it looks for the Physics2D calls)
        new Pass("crowd", Game, HookEnemyCount),
        new Pass("crowd", Game, HookShadows),  // after HookCharacterLateUpdate (ShadowMaker.MrbSprite) and HookSameTransformWrites
        new Pass("crowd", Game, ProfileCrowdCalls),  // after the other perf passes, so their calls are timed too
        // The test harness (DiagPasses.cs, docs/diag.md); TimeUpdateRoots last, so its timing is outermost.
        new Pass("diag", Game, HookDiagInstall),
        new Pass("diag", Game, HookLevelEvents),
        new Pass("perf", Game, HookLoadHold),  // PerfLoadPasses.cs: first in LoadLevel, so after LoadStarted
        new Pass("diag", Game, PatchAutoplayLead),
        new Pass("diag", Game, AddVitaMemoryReaders),
        new Pass("diag", Any, TimeUpdateRoots),
        new Pass("diag", Game, TraceGameCalls),  // a measurement build only (MRB_EXC_TRACE=1); after TimeUpdateRoots, outermost
        new Pass("diag", Firstpass, TraceGameCalls),
        // After the others: what they leave must not reach a native library the PS Vita lacks.
        new Pass("native", Any, CheckNativeLibraries),
    };

    static readonly Dictionary<string, string> renamed = new Dictionary<string, string>();
    static readonly Dictionary<string, TypeDefinition> compat = new Dictionary<string, TypeDefinition>();
    static readonly List<string> problems = new List<string>();
    static readonly Dictionary<string, int> matches = new Dictionary<string, int>();
    static readonly List<string> report = new List<string>();

    static void Count(string rule, int sites)
    {
        int sum;
        matches.TryGetValue(rule, out sum);
        matches[rule] = sum + sites;
    }

    static void Problem(ModuleDefinition module, string text)
    {
        problems.Add(module.Assembly.Name.Name + ": " + text);
    }

    // The input's references name the game assemblies by their new names once renamed; their files keep
    // the original ones.
    class RenamedResolver : DefaultAssemblyResolver
    {
        public override AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            string original = renamed.Where(p => p.Value == name.Name).Select(p => p.Key).FirstOrDefault();
            return base.Resolve(original == null ? name : new AssemblyNameReference(original, name.Version));
        }
    }

    static int Main(string[] args)
    {
        if (args.Length != 5)
        {
            Console.WriteLine("usage: MrbRewriter <input dir> <output dir> <MrbCompat.dll> <Name[=NewName],...> <verify dir;...>");
            return 2;
        }
        string input = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]), compatPath = Path.GetFullPath(args[2]);
        var wanted = new List<string>();
        foreach (string item in args[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = item.Split('=');
            wanted.Add(parts[0]);
            if (parts.Length == 2) renamed[parts[0]] = parts[1];
        }
        string[] verifyDirs = args[4].Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        ModuleDefinition compatModule = ModuleDefinition.ReadModule(compatPath);
        foreach (TypeDefinition type in AllTypes(compatModule.Types)) compat[type.FullName] = type;

        string[] absent = wanted.Where(n => !File.Exists(Path.Combine(input, n + ".dll"))).ToArray();
        if (absent.Length > 0)
        {
            Console.WriteLine("MISSING assemblies, not in " + input + ": " + string.Join(", ", absent));
            return 2;
        }
        Directory.CreateDirectory(output);
        var resolver = new RenamedResolver();
        foreach (string dir in resolver.GetSearchDirectories()) resolver.RemoveSearchDirectory(dir);
        resolver.AddSearchDirectory(input);
        resolver.AddSearchDirectory(Path.GetDirectoryName(compatPath));
        foreach (string name in wanted)
        {
            using (AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(Path.Combine(input, name + ".dll"),
                       new ReaderParameters { AssemblyResolver = resolver }))
            {
                string line = Rewrite(assembly, name);
                string destination = Path.Combine(output, assembly.Name.Name + ".dll");
                assembly.Write(destination);
                Console.WriteLine(name + ".dll -> " + Path.GetFileName(destination) + line);
            }
        }
        Verify(output, verifyDirs.Concat(new[] { Path.GetDirectoryName(compatPath) }));
        Console.WriteLine("sites per rule:");
        foreach (KeyValuePair<string, int> rule in matches.OrderBy(m => m.Key, StringComparer.Ordinal))
            Console.WriteLine("  " + rule.Key + " = " + rule.Value);
        foreach (string line in report) Console.WriteLine("NOTE " + line);
        foreach (string problem in problems.Distinct()) Console.WriteLine("UNRESOLVED " + problem);
        string[] unmatched = matches.Where(m => m.Value == 0).Select(m => m.Key).ToArray();
        foreach (string rule in unmatched) Console.WriteLine("NO MATCH " + rule + " (the game no longer has what it expects)");
        return problems.Count > 0 ? 3 : unmatched.Length > 0 ? 4 : 0;
    }

    static string Rewrite(AssemblyDefinition assembly, string original)
    {
        ModuleDefinition module = assembly.MainModule;
        string newName;
        if (renamed.TryGetValue(original, out newName))
        {
            assembly.Name.Name = newName;
            module.Name = newName + ".dll";
        }
        foreach (AssemblyNameReference reference in module.AssemblyReferences)
            if (renamed.TryGetValue(reference.Name, out newName)) reference.Name = newName;

        var sizes = new Dictionary<MethodDefinition, long>();
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody)) sizes[method] = BodySize(method.Body);
        var groups = new List<string>();
        var lines = new Dictionary<string, string>();
        foreach (Pass pass in Passes)
        {
            if (pass.Assembly != Any && pass.Assembly != original) continue;
            int sites;
            try
            {
                sites = pass.Run(module);
            }
            catch (Exception exception)
            {
                Problem(module, "pass " + pass.Name + " failed: " + exception.Message);
                sites = 0;
            }
            Count("pass " + pass.Name, sites);
            if (!lines.ContainsKey(pass.Group))
            {
                groups.Add(pass.Group);
                lines[pass.Group] = "\n  " + pass.Group + ":";
            }
            lines[pass.Group] += " " + pass.Name + "=" + sites;
        }
        int widened = WidenChangedBodies(module, sizes);
        CheckStacks(module);
        return " widenedBodies=" + widened + string.Concat(groups.Select(g => lines[g]));
    }

    // Every type and member the written assemblies reference must resolve against each other, MrbCompat
    // and what the PS Vita build links them with, as Unity's linker resolves them: a reference to an API
    // the PS Vita's UnityEngine lacks (MovieTexture) fails the build there only after the whole player
    // build. The input folder isn't searched: its UnityEngine is the Windows player's.
    static void Verify(string output, IEnumerable<string> references)
    {
        var resolver = new DefaultAssemblyResolver();
        foreach (string dir in resolver.GetSearchDirectories()) resolver.RemoveSearchDirectory(dir);
        resolver.AddSearchDirectory(output);
        foreach (string dir in references) resolver.AddSearchDirectory(dir);
        foreach (string file in Directory.GetFiles(output, "*.dll"))
        {
            using (ModuleDefinition module = ModuleDefinition.ReadModule(file, new ReaderParameters { AssemblyResolver = resolver }))
            {
                foreach (TypeReference type in module.GetTypeReferences())
                {
                    try { if (type.Resolve() == null) Problem(module, "verify type " + type.FullName); }
                    catch (AssemblyResolutionException e) { Problem(module, "verify type " + type.FullName + " (" + e.AssemblyReference.Name + ")"); }
                }
                foreach (MemberReference member in module.GetMemberReferences())
                {
                    if (member.DeclaringType is ArrayType) continue;
                    try
                    {
                        var method = member as MethodReference;
                        var field = member as FieldReference;
                        if ((method != null && method.Resolve() == null) || (field != null && field.Resolve() == null))
                            Problem(module, "verify member " + member.FullName);
                    }
                    catch (AssemblyResolutionException e) { Problem(module, "verify member " + member.FullName + " (" + e.AssemblyReference.Name + ")"); }
                }
            }
        }
    }

    // MrbCompat's method MrbCompat.<type>.<name> (the only one of that name), imported.
    static MethodReference CompatMethod(ModuleDefinition module, string type, string name)
    {
        TypeDefinition definition;
        if (!compat.TryGetValue("MrbCompat." + type, out definition)) throw new InvalidOperationException("MrbCompat has no type " + type);
        return module.ImportReference(definition.Methods.Single(m => m.Name == name));
    }

    // A game type a pass needs, counted: it must be in the assembly.
    static TypeDefinition GameType(ModuleDefinition module, string name)
    {
        TypeDefinition type = module.GetType(name);
        Count("type " + name, type == null ? 0 : 1);
        return type;
    }

    static long BodySize(MethodBody body)
    {
        long size = 0;
        foreach (Instruction instruction in body.Instructions) size += instruction.GetSize();
        return ((long)body.Instructions.Count << 32) | size;
    }

    // Cecil writes a short branch whose target ended up out of its reach without complaint: every body a
    // pass changed gets the long branch forms.
    static int WidenChangedBodies(ModuleDefinition module, Dictionary<MethodDefinition, long> sizes)
    {
        int count = 0;
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                long size;
                if (sizes.TryGetValue(method, out size) && size == BodySize(method.Body)) continue;
                if (!method.Body.Instructions.Any(i => i.OpCode.OperandType == OperandType.ShortInlineBrTarget)) continue;
                WidenBranches(method.Body);
                count++;
            }
        return count;
    }

    // IL2CPP compiles IL without verifying it: a pass that unbalanced a stack would show only as a crash on
    // the PS Vita. Every body is followed (Stack.cs); a depth that differs where paths meet, an underflow, a
    // ret without its value alone on the stack, or a path off the body's end is UNRESOLVED.
    static void CheckStacks(ModuleDefinition module)
    {
        foreach (TypeDefinition type in AllTypes(module.Types))
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                if (method.Body.Instructions.Count == 0)
                {
                    Problem(module, "stack: empty body " + method.FullName);
                    continue;
                }
                Dictionary<Instruction, Instruction[]> before;
                try { before = StackProducers(method); }
                catch (InvalidOperationException e)
                {
                    Problem(module, "stack: " + e.Message + " in " + method.FullName);
                    continue;
                }
                int returned = method.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
                foreach (KeyValuePair<Instruction, Instruction[]> reached in before)
                {
                    Instruction at = reached.Key;
                    FlowControl flow = at.OpCode.FlowControl;
                    if (at.OpCode.Code == Code.Ret && reached.Value.Length != returned)
                        Problem(module, "stack: " + reached.Value.Length + " values at " + at + " in " + method.FullName);
                    else if (at.Next == null && flow != FlowControl.Branch && flow != FlowControl.Return && flow != FlowControl.Throw &&
                             at.OpCode.Code != Code.Endfinally && at.OpCode.Code != Code.Endfilter)
                        Problem(module, "stack: runs off the end after " + at + " in " + method.FullName);
                }
            }
    }
}
