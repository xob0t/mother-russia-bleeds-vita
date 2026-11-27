using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The performance work's passes (MrbCompat Perf*, tools/compat/Perf*.cs; docs/perf.md). Each hook's rule checks
// its own flag and the platform: off the PS Vita, or with the flag set to "game", the game runs as shipped.
partial class MrbRewriter
{
    // PerfGc (the held garbage collector) collects where a stop doesn't show:
    // - GameManager.InitStart (a scene's start, a checkpoint restart) starts with PerfGc.SceneStart();
    // - Toolbox.Pause(int) (the pause menu opens) starts with PerfGc.Paused().
    static int HookGcPoints(ModuleDefinition module)
    {
        int count = 0;
        TypeDefinition manager = GameType(module, "GameManager");
        if (manager != null)
        {
            Prepend(MenuMethod(manager, "InitStart"), Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfGc", "SceneStart")));
            count++;
        }
        TypeDefinition toolbox = GameType(module, "Toolbox");
        if (toolbox != null)
        {
            MethodDefinition pause = toolbox.Methods.Single(m => m.Name == "Pause" && HasParameters(m, "System.Int32") && m.HasBody);
            Prepend(pause, Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfGc", "Paused")));
            count++;
        }
        Count("perf gc points", count);
        return count;
    }

    // PerfParticles: ParticleCheck.LateUpdate (the blood particles' placement) starts with
    //   if (PerfParticles.Skip(this, this.particle_system)) return;
    static int HookParticleCheck(ModuleDefinition module)
    {
        TypeDefinition check = GameType(module, "ParticleCheck");
        if (check == null) return 0;
        FieldDefinition system = check.Fields.Single(f => f.Name == "particle_system");
        ReturnAtStartIf(MenuMethod(check, "LateUpdate"), OpCodes.Brtrue,
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, system),
                        Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfParticles", "Skip")));
        Count("perf ParticleCheck.LateUpdate", 1);
        return 1;
    }

    // PerfParticles: the game's ParticleSystem.Play(), Play(bool), Emit(int) and Emit(EmitParams, int) become
    // PerfParticles.Played/PlayedWith/Emitted/EmittedWith (the same arguments, the instance first), which note the
    // system's frame and make the call: the skip then knows which systems can have new particles without asking
    // them in LateUpdate.
    static int HookParticleEmits(ModuleDefinition module)
    {
        var wrappers = new Dictionary<string, MethodReference>
        {
            { "Play()", CompatMethod(module, "PerfParticles", "Played") },
            { "Play(System.Boolean)", CompatMethod(module, "PerfParticles", "PlayedWith") },
            { "Emit(System.Int32)", CompatMethod(module, "PerfParticles", "Emitted") },
            { "Emit(UnityEngine.ParticleSystem/EmitParams,System.Int32)", CompatMethod(module, "PerfParticles", "EmittedWith") },
        };
        int count = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
            foreach (Instruction instruction in method.Body.Instructions)
            {
                var called = instruction.Operand as MethodReference;
                if ((instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) || called == null || !called.HasThis ||
                    called.DeclaringType.FullName != "UnityEngine.ParticleSystem")
                    continue;
                string key = called.Name + "(" + string.Join(",", called.Parameters.Select(p => p.ParameterType.FullName).ToArray()) + ")";
                MethodReference wrapper;
                if (!wrappers.TryGetValue(key, out wrapper)) continue;
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = wrapper;
                count++;
            }
        if (count < 40) throw new InvalidOperationException("ParticleSystem Play/Emit: " + count + " calls, expected about 50");
        Count("perf ParticleSystem Play/Emit notes", count);
        return count;
    }

    // PerfThrottle: SpriteManager.Update (decors ahead shown once within two screens) starts with
    //   if (PerfThrottle.SkipDecors()) return;
    static int HookDecorCheck(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "SpriteManager");
        if (manager == null) return 0;
        ReturnAtStartIf(MenuMethod(manager, "Update"), OpCodes.Brtrue, Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfThrottle", "SkipDecors")));
        Count("perf SpriteManager.Update", 1);
        return 1;
    }

    // PerfInput (Rewired direct): Rewired_Core's InputManager_Base.Update starts with
    //   if (PerfInput.SkipRewired()) return;
    static int SkipRewiredFrame(ModuleDefinition module)
    {
        TypeDefinition manager = AllTypes(module.Types).SingleOrDefault(t => t.Name == "InputManager_Base");
        if (manager == null) return 0;
        ReturnAtStartIf(MenuMethod(manager, "Update"), OpCodes.Brtrue, Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfInput", "SkipRewired")));
        Count("perf InputManager_Base.Update", 1);
        return 1;
    }

    // PerfInput: the game's reads through Rewired.Player by action name go through MrbRewiredDirect, a class this adds
    // to the game assembly (it references Rewired; MrbCompat doesn't):
    //   static bool GetButton(Player p, string a)
    //   { int m = PerfInput.Answering(); if (m == 1) return PerfInput.Button(p.id, a);
    //     bool r = p.GetButton(a); if (m == 2) PerfInput.CheckBool(r, p.id, a, 0); return r; }
    // and the same for GetButtonDown, GetButtonUp, GetNegativeButtonDown (bool) and GetAxis, GetAxisRaw (float).
    static readonly string[][] DirectReads =
    {
        new[] { "GetButton", "Button", "0" },
        new[] { "GetButtonDown", "ButtonDown", "1" },
        new[] { "GetButtonUp", "ButtonUp", "2" },
        new[] { "GetNegativeButtonDown", "NegativeButtonDown", "3" },
        new[] { "GetAxis", "Axis", "4" },
        new[] { "GetAxisRaw", "Axis", "5" },
    };

    static int AnswerRewiredDirect(ModuleDefinition module)
    {
        if (module.GetType("MrbRewiredDirect") != null) throw new InvalidOperationException("MrbRewiredDirect is already there");
        // The reads, by method name, as the game's code references them.
        var sites = new List<Tuple<MethodDefinition, Instruction>>();
        var references = new Dictionary<string, MethodReference>();
        foreach (MethodDefinition method in Bodies(module).ToArray())
            foreach (Instruction instruction in method.Body.Instructions)
            {
                var called = instruction.Operand as MethodReference;
                if (called == null || (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt)) continue;
                if (called.DeclaringType.FullName != "Rewired.Player" || !called.HasThis) continue;
                if (!DirectReads.Any(r => r[0] == called.Name) || !HasParameters(called, "System.String")) continue;
                references[called.Name] = called;
                sites.Add(Tuple.Create(method, instruction));
            }
        if (sites.Count == 0) return 0;
        MethodReference anyRead = references.Values.First();
        TypeReference player = anyRead.DeclaringType;
        MethodReference getId = module.ImportReference(player.Resolve().Methods.Single(m => m.Name == "get_id" && m.Parameters.Count == 0));
        var holder = new TypeDefinition("", "MrbRewiredDirect", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                        module.TypeSystem.Object);
        module.Types.Add(holder);
        MethodReference answering = CompatMethod(module, "PerfInput", "Answering");
        var wrappers = new Dictionary<string, MethodDefinition>();
        foreach (string[] read in DirectReads)
        {
            MethodReference original;
            if (!references.TryGetValue(read[0], out original)) continue;
            bool isFloat = original.ReturnType.MetadataType == MetadataType.Single;
            var wrapper = new MethodDefinition(read[0], MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, original.ReturnType);
            wrapper.Parameters.Add(new ParameterDefinition("player", ParameterAttributes.None, player));
            wrapper.Parameters.Add(new ParameterDefinition("action", ParameterAttributes.None, module.TypeSystem.String));
            var mode = new VariableDefinition(module.TypeSystem.Int32);
            var result = new VariableDefinition(original.ReturnType);
            wrapper.Body.Variables.Add(mode);
            wrapper.Body.Variables.Add(result);
            wrapper.Body.InitLocals = true;
            ILProcessor il = wrapper.Body.GetILProcessor();
            Instruction rewired = Instruction.Create(OpCodes.Ldarg_0), done = Instruction.Create(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Call, answering);
            il.Emit(OpCodes.Stloc, mode);
            il.Emit(OpCodes.Ldloc, mode);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Bne_Un, rewired);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, getId);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, CompatMethod(module, "PerfInput", read[1]));
            il.Emit(OpCodes.Ret);
            il.Append(rewired);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, original);
            il.Emit(OpCodes.Stloc, result);
            il.Emit(OpCodes.Ldloc, mode);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Bne_Un, done);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, getId);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, int.Parse(read[2]));
            il.Emit(OpCodes.Call, CompatMethod(module, "PerfInput", isFloat ? "CheckFloat" : "CheckBool"));
            il.Append(done);
            il.Emit(OpCodes.Ret);
            holder.Methods.Add(wrapper);
            wrappers[read[0]] = wrapper;
        }
        foreach (var site in sites)
        {
            var called = (MethodReference)site.Item2.Operand;
            site.Item2.OpCode = OpCodes.Call;
            site.Item2.Operand = wrappers[called.Name];
        }
        foreach (string[] read in DirectReads)
            Count("perf Rewired.Player." + read[0] + " reads", sites.Count(s => ((MethodReference)s.Item2.Operand).Name == read[0]));
        return sites.Count;
    }

    // PerfCache: the game's calls to Camera.main and LayerMask.NameToLayer(string) go to PerfCache.MainCamera() and
    // PerfCache.NameToLayer(string).
    static int HookEngineLookups(ModuleDefinition module)
    {
        MethodReference camera = CompatMethod(module, "PerfCache", "MainCamera"), layer = CompatMethod(module, "PerfCache", "NameToLayer");
        int cameras = 0, layers = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
            foreach (Instruction instruction in method.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Call) continue;
                if (Calls(instruction, "UnityEngine.Camera", "get_main"))
                {
                    instruction.Operand = camera;
                    cameras++;
                }
                else if (Calls(instruction, "UnityEngine.LayerMask", "NameToLayer"))
                {
                    instruction.Operand = layer;
                    layers++;
                }
            }
        Count("perf Camera.main reads", cameras);
        Count("perf LayerMask.NameToLayer calls", layers);
        return cameras + layers;
    }

    // PerfMenu (-mrb-menu-anim hidden pauses the Menu scene's hidden UI Animators): every GetComponent<Animator>(),
    // GetComponentInChildren<Animator>() and GetComponentInParent<Animator>() of the game, on a Component or a
    // GameObject, goes on with PerfMenu.Wake(animator), which resumes a paused Animator before the game's code uses
    // it (the game's Play and SetTrigger on a disabled Animator are lost) and returns it. Menu alone has 169.
    static int HookMenuAnimators(ModuleDefinition module)
    {
        TypeDefinition menu = GameType(module, "Menu");
        if (menu == null) return 0;
        MethodReference wake = CompatMethod(module, "PerfMenu", "Wake");
        var names = new HashSet<string> { "GetComponent", "GetComponentInChildren", "GetComponentInParent" };
        int count = 0, inMenu = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
        {
            Instruction[] calls = method.Body.Instructions.Where(i =>
            {
                var called = i.Operand as GenericInstanceMethod;
                return (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && called != null && names.Contains(called.Name) &&
                       called.Parameters.Count == 0 && called.GenericArguments.Count == 1 &&
                       called.GenericArguments[0].FullName == "UnityEngine.Animator" &&
                       (called.DeclaringType.FullName == "UnityEngine.Component" || called.DeclaringType.FullName == "UnityEngine.GameObject");
            }).ToArray();
            foreach (Instruction call in calls) InsertAfter(method.Body.GetILProcessor(), call, Instruction.Create(OpCodes.Call, wake));
            count += calls.Length;
            if (OuterType(method.DeclaringType) == menu) inMenu += calls.Length;
        }
        if (inMenu < 100) throw new InvalidOperationException("Menu: " + inMenu + " GetComponent<Animator>() calls, expected about 169");
        Count("perf Menu GetComponent<Animator> wakes", inMenu);
        Count("perf other GetComponent<Animator> wakes", count - inMenu);
        return count;
    }
}
