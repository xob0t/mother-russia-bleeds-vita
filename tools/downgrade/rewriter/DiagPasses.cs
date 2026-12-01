using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The test and measurement harness's passes (MrbCompat Diag*, tools/compat/Diag*.cs; docs/diag.md). Every hook
// returns at once unless a -mrb-* harness flag is given: the game runs as shipped without one.
partial class DowngradeAssemblies
{
    // GameManager.Awake and Toolbox.Awake start with DiagFlags.Install(): the PC player runs no
    // RuntimeInitializeOnLoadMethod of MrbCompat (the PS Vita build does, before the first scene), and these are
    // the first of the game's objects to wake. Install runs once and reads the flags.
    static int HookDiagInstall(ModuleDefinition module)
    {
        MethodReference install = CompatMethod(module, "DiagFlags", "Install");
        int count = 0;
        foreach (string name in new[] { "GameManager", "Toolbox" })
        {
            TypeDefinition type = GameType(module, name);
            if (type == null) continue;
            Prepend(MenuMethod(type, "Awake"), Instruction.Create(OpCodes.Call, install));
            count++;
        }
        return count;
    }

    // Where scenes load and start, and the game's waits for Start (DiagLevels):
    // - GameManager.LoadLevel(name, with_loading) starts with DiagLevels.LoadStarted(name);
    // - GameManager.InitAwake and InitStart end with SceneAwake(current_scene) and LevelStarted(current_scene);
    // - GameManager.IsStartPressed starts with "if (DiagLevels.SkipPressed(current_scene)) return true;" (the
    //   cinematics', travellings', intro's and score screens' skip), IsNextPressed (Jump or Punch: the next line
    //   of a dialog, the score screen's next page) with "if (DiagLevels.NextPressed(current_scene)) return true;";
    // - GameLoader.LoadNewScene (an iterator) waits for IsStartPressed() once the level is loaded; its answer
    //   goes through DiagLevels.ContinueLoading(bool).
    static int HookLevelEvents(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "GameManager");
        TypeDefinition loader = GameType(module, "GameLoader");
        if (manager == null || loader == null) return 0;
        FieldDefinition scene = manager.Fields.Single(f => f.Name == "current_scene" && f.IsStatic);
        int count = 0;

        MethodDefinition load = manager.Methods.Single(m => m.Name == "LoadLevel" && HasParameters(m, "System.String", "System.Boolean"));
        Prepend(load, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, CompatMethod(module, "DiagLevels", "LoadStarted")));
        count++;

        foreach (var hook in new[] { Tuple.Create("InitAwake", "SceneAwake"), Tuple.Create("InitStart", "LevelStarted") })
        {
            MethodReference rule = CompatMethod(module, "DiagLevels", hook.Item2);
            int rets = BeforeRets(MenuMethod(manager, hook.Item1), () => new[] { Instruction.Create(OpCodes.Ldsfld, scene), Instruction.Create(OpCodes.Call, rule) });
            Count("diag GameManager." + hook.Item1, rets);
            count += rets;
        }

        foreach (var hook in new[] { Tuple.Create("IsStartPressed", "SkipPressed"), Tuple.Create("IsNextPressed", "NextPressed") })
        {
            MethodDefinition pressed = manager.Methods.Single(m => m.Name == hook.Item1 && m.Parameters.Count == 0);
            Instruction first = pressed.Body.Instructions[0];
            Prepend(pressed, Instruction.Create(OpCodes.Ldsfld, scene), Instruction.Create(OpCodes.Call, CompatMethod(module, "DiagLevels", hook.Item2)),
                    Instruction.Create(OpCodes.Brfalse, first), Instruction.Create(OpCodes.Ldc_I4_1), Instruction.Create(OpCodes.Ret));
            count++;
        }

        MethodReference continueLoading = CompatMethod(module, "DiagLevels", "ContinueLoading");
        int waits = 0;
        foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == loader && m.DeclaringType.Name.Contains("LoadNewScene")))
            foreach (Instruction call in method.Body.Instructions.Where(i => Calls(i, "GameManager", "IsStartPressed")).ToArray())
            {
                InsertAfter(method.Body.GetILProcessor(), call, Instruction.Create(OpCodes.Call, continueLoading));
                waits++;
            }
        if (waits != 1) throw new InvalidOperationException("GameLoader.LoadNewScene calls IsStartPressed " + waits + " times, not once");
        Count("diag GameLoader.LoadNewScene wait", waits);
        return count + waits;
    }

    // -mrb-autoplay (DiagAutoplay): Player.FollowPlayer, what a bot does with no enemy in sight, starts with
    //   if (DiagAutoplay.Leads(this)) { this.Move(DiagAutoplay.LeadX(), DiagAutoplay.LeadY(), 1f); return; }
    // so a bot playing player 1 alone walks on instead of following itself.
    static int PatchAutoplayLead(ModuleDefinition module)
    {
        TypeDefinition player = GameType(module, "Player");
        TypeDefinition character = GameType(module, "Character");
        if (player == null || character == null) return 0;
        MethodDefinition follow = MenuMethod(player, "FollowPlayer");
        MethodDefinition move = character.Methods.Single(m => m.Name == "Move" && HasParameters(m, "System.Single", "System.Single", "System.Single"));
        Instruction first = follow.Body.Instructions[0];
        Prepend(follow,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "DiagAutoplay", "Leads")),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "DiagAutoplay", "LeadX")),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "DiagAutoplay", "LeadY")),
                Instruction.Create(OpCodes.Ldc_R4, 1f),
                Instruction.Create(OpCodes.Callvirt, module.ImportReference(move)),
                Instruction.Create(OpCodes.Ret));
        return 1;
    }

    // -mrb-heartbeat's free memory on the PS Vita: UnityEngine.PSVita.Diagnostics.GetFreeMemoryLPDDR, CDRAM and
    // PHYSCONT exist only in the PS Vita player's UnityEngine (not the editor's, which MrbCompat is compiled
    // against), and found by reflection alone they don't survive the player build's stripping (tested in Vita3K).
    // The game assembly gets a class MrbDiagVita whose static FreeLPDDR(), FreeCDRAM() and FreePHYSCONT() call
    // them directly, so the linker keeps them; DiagHeartbeat calls those by reflection, on the PS Vita only (no
    // other player has the type: the methods are never compiled there).
    static int AddVitaMemoryReaders(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        TypeDefinition diagnostics;
        if (!target.TryGetValue("UnityEngine.PSVita.Diagnostics", out diagnostics)) return 0;
        if (module.GetType("MrbDiagVita") != null) throw new InvalidOperationException("MrbDiagVita is already there");
        var holder = new TypeDefinition("", "MrbDiagVita", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                        module.TypeSystem.Object);
        foreach (string memory in new[] { "LPDDR", "CDRAM", "PHYSCONT" })
        {
            MethodReference targetMethod = module.ImportReference(diagnostics.Methods.Single(m => m.Name == "GetFreeMemory" + memory));
            var reader = new MethodDefinition("Free" + memory, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.Int32);
            ILProcessor il = reader.Body.GetILProcessor();
            il.Emit(OpCodes.Call, targetMethod);
            il.Emit(OpCodes.Ret);
            holder.Methods.Add(reader);
        }
        module.Types.Add(holder);
        return 3;
    }

    // -mrb-phases (DiagPhases): every Unity message below of every MonoBehaviour, in each assembly, becomes
    //   if (DiagPhaseGate.On) DiagPhases.Enter(id); ...  and before each ret  if (DiagPhaseGate.On) DiagPhases.Exit(id);
    // with ids unique across the assemblies; each assembly gets a class MrbDiagPhaseNames whose static Names()
    // lists "id kind Type.Method" (kind 0 FixedUpdate, 1 Update, 2 LateUpdate, 3 a camera's message).
    static readonly Dictionary<string, int> PhaseKinds = new Dictionary<string, int>
    {
        { "FixedUpdate", 0 }, { "Update", 1 }, { "LateUpdate", 2 }, { "OnPreCull", 3 }, { "OnPreRender", 3 }, { "OnPostRender", 3 },
        { "OnRenderImage", 3 }, { "OnWillRenderObject", 3 },
    };
    static int nextPhaseId;

    static int TimeUpdateRoots(ModuleDefinition module)
    {
        if (module.GetType("MrbDiagPhaseNames") != null) throw new InvalidOperationException("MrbDiagPhaseNames is already there");
        TypeDefinition gateType;
        if (!compat.TryGetValue("MrbCompat.DiagPhaseGate", out gateType)) throw new InvalidOperationException("MrbCompat has no DiagPhaseGate");
        if (gateType.Methods.Any(m => m.IsConstructor && m.IsStatic)) throw new InvalidOperationException("DiagPhaseGate has a static constructor");
        FieldReference gate = module.ImportReference(gateType.Fields.Single(f => f.Name == "On"));
        MethodReference enter = CompatMethod(module, "DiagPhases", "Enter"), exit = CompatMethod(module, "DiagPhases", "Exit");
        var lines = new List<string>();
        foreach (TypeDefinition type in AllTypes(module.Types).Where(IsBehaviour).ToArray())
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody && !m.IsStatic && !m.HasGenericParameters && PhaseKinds.ContainsKey(m.Name) &&
                                                                         m.ReturnType.MetadataType == MetadataType.Void).ToArray())
            {
                int id = nextPhaseId++;
                lines.Add(id + " " + PhaseKinds[method.Name] + " " + type.Name + "." + method.Name);
                Instruction first = method.Body.Instructions[0];
                Prepend(method, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
                        Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, enter));
                foreach (Instruction ret in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
                    InsertBeforeRetarget(method, ret, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, ret),
                                         Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, exit));
            }

        var holder = new TypeDefinition("", "MrbDiagPhaseNames", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                         module.TypeSystem.Object);
        var names = new MethodDefinition("Names", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        ILProcessor il = names.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, string.Join("\n", lines.ToArray()));
        il.Emit(OpCodes.Ret);
        holder.Methods.Add(names);
        module.Types.Add(holder);
        report.Add("phases: " + lines.Count + " Unity messages timed in " + module.Assembly.Name.Name);
        return lines.Count;
    }

    // -mrb-exc-trace (DiagThrown): in a measurement build only (MRB_EXC_TRACE=1 in the rewriter's environment), every
    // method with a body of the game's own types, property accessors and static constructors left out, becomes
    //   if (DiagThrownGate.On) DiagThrown.Enter(id); ...  and before each ret  if (DiagThrownGate.On) DiagThrown.Exit(id);
    // with ids unique across the assemblies; each assembly gets a class MrbDiagTraceNames whose static Names() lists
    // "id Type.Method". After TimeUpdateRoots, so it is outermost.
    static int nextTraceId;

    static int TraceGameCalls(ModuleDefinition module)
    {
        if (Environment.GetEnvironmentVariable("MRB_EXC_TRACE") != "1")
        {
            Count("exc trace: not added (MRB_EXC_TRACE unset)", 1);
            if (module.Assembly.Name.Name == "MRB.Game") report.Add("exc trace: not added (set MRB_EXC_TRACE=1 for a measurement build)");
            return 1;
        }
        if (module.GetType("MrbDiagTraceNames") != null) throw new InvalidOperationException("MrbDiagTraceNames is already there");
        TypeDefinition gateType;
        if (!compat.TryGetValue("MrbCompat.DiagThrownGate", out gateType)) throw new InvalidOperationException("MrbCompat has no DiagThrownGate");
        if (gateType.Methods.Any(m => m.IsConstructor && m.IsStatic)) throw new InvalidOperationException("DiagThrownGate has a static constructor");
        FieldReference gate = module.ImportReference(gateType.Fields.Single(f => f.Name == "On"));
        MethodReference enter = CompatMethod(module, "DiagThrown", "Enter"), exit = CompatMethod(module, "DiagThrown", "Exit");
        var lines = new List<string>();
        foreach (TypeDefinition type in AllTypes(module.Types).Where(t => !t.Name.StartsWith("Mrb") && t.Name != "<Module>").ToArray())
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody && !m.IsGetter && !m.IsSetter && !(m.IsConstructor && m.IsStatic)).ToArray())
            {
                int id = nextTraceId++;
                lines.Add(id + " " + type.FullName.Replace('/', '+') + "." + method.Name);
                Instruction first = method.Body.Instructions[0];
                Prepend(method, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
                        Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, enter));
                foreach (Instruction ret in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
                    InsertBeforeRetarget(method, ret, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, ret),
                                         Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, exit));
            }
        var holder = new TypeDefinition("", "MrbDiagTraceNames", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                         module.TypeSystem.Object);
        var names = new MethodDefinition("Names", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        ILProcessor il = names.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, string.Join("\n", lines.ToArray()));
        il.Emit(OpCodes.Ret);
        holder.Methods.Add(names);
        module.Types.Add(holder);
        report.Add("exc trace: " + lines.Count + " methods traced in " + module.Assembly.Name.Name);
        return lines.Count;
    }

    static bool IsBehaviour(TypeDefinition type)
    {
        try
        {
            for (TypeReference at = type.BaseType; at != null; )
            {
                if (at.FullName == "UnityEngine.MonoBehaviour") return true;
                TypeDefinition resolved = at.Resolve();
                if (resolved == null) return false;
                at = resolved.BaseType;
            }
        }
        catch (AssemblyResolutionException)
        {
        }
        return false;
    }
}
