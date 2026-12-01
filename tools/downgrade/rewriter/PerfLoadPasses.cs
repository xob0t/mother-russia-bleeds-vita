using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Level loads (MrbCompat PerfLoad*, tools/compat/PerfLoad*.cs; docs/loading.md). Each hook's rule checks its own
// flag: without one, a load runs as shipped except for the PS Vita defaults PerfLoad.cs lists.
partial class DowngradeAssemblies
{
    // In the game's assembly:
    // - GameManager.LoadLevel(name, with_loading) starts with PerfLoad.Requested(name);
    // - GameLoader.Awake starts with PerfLoad.LoaderAwake();
    // - GameLoader.LoadNewScene's SceneManager.LoadSceneAsync(level, mode) result goes through PerfLoad.Track(op),
    //   and its two Object.Destroy(GameObject.Find("LoadingCamera")) become PerfLoad.DestroyCamera(...);
    // - GameManager.InitAwake ends with PerfLoad.SceneAwake(current_scene);
    // - GameManager.InitStart starts with PerfLoad.SceneStarted().
    // In every assembly, each MonoBehaviour's Awake, OnEnable and Start (void, instance) becomes
    //   if (PerfLoadGate.On) PerfLoadTimes.Enter(id); ...  and before each ret  if (PerfLoadGate.On) PerfLoadTimes.Exit(id);
    // with ids unique across the assemblies, and the assembly gets a class MrbPerfLoadNames whose static Names()
    // lists "id Type.Method".
    static int HookLoad(ModuleDefinition module)
    {
        int count = 0;
        if (module.GetType("GameManager") != null) count += HookLoadEvents(module);
        count += TimeLoadMessages(module);
        return count;
    }

    static int HookLoadEvents(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "GameManager");
        TypeDefinition loader = GameType(module, "GameLoader");
        if (manager == null || loader == null) return 0;
        FieldDefinition scene = manager.Fields.Single(f => f.Name == "current_scene" && f.IsStatic);
        int count = 0;

        MethodDefinition load = manager.Methods.Single(m => m.Name == "LoadLevel" && HasParameters(m, "System.String", "System.Boolean"));
        Prepend(load, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfLoad", "Requested")));
        count++;

        Prepend(MenuMethod(loader, "Awake"), Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfLoad", "LoaderAwake")));
        count++;

        MethodReference track = CompatMethod(module, "PerfLoad", "Track");
        int asyncCalls = 0;
        foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == loader && m.DeclaringType.Name.Contains("LoadNewScene")))
            foreach (Instruction call in method.Body.Instructions.Where(i => Calls(i, "UnityEngine.SceneManagement.SceneManager", "LoadSceneAsync")).ToArray())
            {
                InsertAfter(method.Body.GetILProcessor(), call, Instruction.Create(OpCodes.Call, track));
                asyncCalls++;
            }
        if (asyncCalls != 1) throw new InvalidOperationException("GameLoader.LoadNewScene calls LoadSceneAsync " + asyncCalls + " times, not once");
        Count("perf load GameLoader.LoadNewScene LoadSceneAsync", asyncCalls);
        count += asyncCalls;

        // Object.Destroy(GameObject.Find("LoadingCamera")) -> PerfLoad.DestroyCamera(...) (-mrb-load-cams).
        MethodReference destroyCamera = CompatMethod(module, "PerfLoad", "DestroyCamera");
        int cameraDestroys = 0;
        foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == loader && m.DeclaringType.Name.Contains("LoadNewScene")))
            foreach (Instruction call in method.Body.Instructions.Where(i => Calls(i, "UnityEngine.Object", "Destroy") && ((MethodReference)i.Operand).Parameters.Count == 1 &&
                                                                         i.Previous != null && Calls(i.Previous, "UnityEngine.GameObject", "Find") &&
                                                                         i.Previous.Previous != null && i.Previous.Previous.OpCode == OpCodes.Ldstr &&
                                                                         (string)i.Previous.Previous.Operand == "LoadingCamera").ToArray())
            {
                call.Operand = destroyCamera;
                cameraDestroys++;
            }
        if (cameraDestroys != 2) throw new InvalidOperationException("GameLoader.LoadNewScene destroys LoadingCamera " + cameraDestroys + " times, not twice");
        Count("perf load GameLoader.LoadNewScene LoadingCamera destroy", cameraDestroys);
        count += cameraDestroys;

        MethodReference awake = CompatMethod(module, "PerfLoad", "SceneAwake");
        int rets = BeforeRets(MenuMethod(manager, "InitAwake"), () => new[] { Instruction.Create(OpCodes.Ldsfld, scene), Instruction.Create(OpCodes.Call, awake) });
        Count("perf load GameManager.InitAwake", rets);
        count += rets;

        Prepend(MenuMethod(manager, "InitStart"), Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfLoad", "SceneStarted")));
        count++;
        return count;
    }

    // GameManager.LoadLevel(name, with_loading) starts with
    //   if (PerfLoad.Hold(name, with_loading)) return;
    // before every other hook in it (this pass runs after the diag passes' LoadStarted): a held call runs none of
    // them, and PerfLoad makes the call again once the port's background loads have read (-mrb-load-hold).
    // Menu.Update starts with "if (PerfLoad.MenuHeld()) return;", so the menu takes no input while its START is held.
    static int HookLoadHold(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "GameManager");
        if (manager == null) return 0;
        MethodDefinition load = manager.Methods.Single(m => m.Name == "LoadLevel" && HasParameters(m, "System.String", "System.Boolean"));
        ReturnAtStartIf(load, OpCodes.Brtrue, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1),
                        Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfLoad", "Hold")));
        Count("perf load GameManager.LoadLevel hold", 1);
        TypeDefinition menu = GameType(module, "Menu");
        if (menu == null) return 1;
        ReturnAtStartIf(MenuMethod(menu, "Update"), OpCodes.Brtrue, Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfLoad", "MenuHeld")));
        Count("perf load Menu.Update held", 1);
        return 2;
    }

    static readonly string[] LoadMessages = { "Awake", "OnEnable", "Start" };
    static int nextLoadId;

    static int TimeLoadMessages(ModuleDefinition module)
    {
        if (module.GetType("MrbPerfLoadNames") != null) throw new InvalidOperationException("MrbPerfLoadNames is already there");
        TypeDefinition gateType;
        if (!compat.TryGetValue("MrbCompat.PerfLoadGate", out gateType)) throw new InvalidOperationException("MrbCompat has no PerfLoadGate");
        if (gateType.Methods.Any(m => m.IsConstructor && m.IsStatic)) throw new InvalidOperationException("PerfLoadGate has a static constructor");
        FieldReference gate = module.ImportReference(gateType.Fields.Single(f => f.Name == "On"));
        MethodReference enter = CompatMethod(module, "PerfLoadTimes", "Enter"), exit = CompatMethod(module, "PerfLoadTimes", "Exit");
        var lines = new List<string>();
        foreach (TypeDefinition type in AllTypes(module.Types).Where(IsBehaviour).ToArray())
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody && !m.IsStatic && !m.HasGenericParameters && m.Parameters.Count == 0 &&
                                                                         LoadMessages.Contains(m.Name) && m.ReturnType.MetadataType == MetadataType.Void).ToArray())
            {
                int id = nextLoadId++;
                lines.Add(id + " " + type.Name + "." + method.Name);
                Instruction first = method.Body.Instructions[0];
                Prepend(method, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
                        Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, enter));
                foreach (Instruction ret in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
                    InsertBeforeRetarget(method, ret, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, ret),
                                         Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, exit));
            }
        if (lines.Count == 0) return 0;

        var holder = new TypeDefinition("", "MrbPerfLoadNames", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                        module.TypeSystem.Object);
        var names = new MethodDefinition("Names", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        ILProcessor il = names.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, string.Join("\n", lines.ToArray()));
        il.Emit(OpCodes.Ret);
        holder.Methods.Add(names);
        module.Types.Add(holder);
        report.Add("load timing: " + lines.Count + " Awake/OnEnable/Start methods in " + module.Assembly.Name.Name);
        return lines.Count;
    }
}
