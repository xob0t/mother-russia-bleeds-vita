using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The performance work's passes (MrbCompat Perf*, tools/compat/Perf*.cs; docs/perf.md). Each hook's rule checks
// its own flag and the platform: off the PS Vita, or with the flag set to "game", the game runs as shipped.
partial class DowngradeAssemblies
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
            Prepend(MenuMethod(manager, "InitStart"),
                    Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfFind", "LevelStarted")),
                    Instruction.Create(OpCodes.Call, CompatMethod(module, "Gc", "LevelStart")));
            count++;
        }
        TypeDefinition toolbox = GameType(module, "Toolbox");
        if (toolbox != null)
        {
            MethodDefinition pause = toolbox.Methods.Single(m => m.Name == "Pause" && HasParameters(m, "System.Int32") && m.HasBody);
            Prepend(pause, Instruction.Create(OpCodes.Call, CompatMethod(module, "Gc", "Paused")));
            count++;
        }
        Count("perf gc points", count);
        return count;
    }

    // PerfParticles: ParticleCheck.LateUpdate (the blood particles' placement) delegates right before
    // InitializeIfNeeded() to PerfParticles.RunLateUpdate(...), which keeps raycast_timer / limit_y_top at exact
    // frame cadence, throttles the GetParticles copy loop, and skips SetParticles when no particle changed.
    static int HookParticleCheck(ModuleDefinition module)
    {
        TypeDefinition check = GameType(module, "ParticleCheck");
        if (check == null) return 0;
        MethodDefinition late = MenuMethod(check, "LateUpdate");
        FieldDefinition system = check.Fields.Single(f => f.Name == "particle_system");
        // Insert fast-path right before InitializeIfNeeded() (after IsPlayerWaiting / IsPlayingFatality check).
        Instruction initCall = late.Body.Instructions.Single(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && Calls(i, "ParticleCheck", "InitializeIfNeeded"));
        Instruction initStart = initCall.Previous;
        if (initStart == null || initStart.OpCode != OpCodes.Ldarg_0)
            throw new InvalidOperationException("ParticleCheck.LateUpdate: expected ldarg.0 before InitializeIfNeeded");
        TypeDefinition manager = GameType(module, "GameManager");
        FieldDefinition delta = manager.Fields.Single(f => f.Name == "delta" && f.IsStatic);
        FieldDefinition following = check.Fields.Single(f => f.Name == "following");
        MethodReference getFightZone = module.ImportReference(following.FieldType.Resolve().Methods.Single(m => m.Name == "GetFightZone" && m.Parameters.Count == 0));
        Instruction ret = late.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        // Handle nullable following safely: following != null ? following.GetFightZone() : Vector2.zero
        MethodReference vec2Zero = module.ImportReference(getFightZone.ReturnType.Resolve().Methods.Single(m => m.Name == "get_zero" && m.IsStatic));
        Instruction noFollow = Instruction.Create(OpCodes.Pop);
        Instruction haveFightZone = Instruction.Create(OpCodes.Ldarg_0);
        InsertBeforeRetarget(late, initStart,
                             Instruction.Create(OpCodes.Ldarg_0),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, system),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, check.Fields.Single(f => f.Name == "main_camera")),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, following),
                             Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Brfalse, noFollow),
                             Instruction.Create(OpCodes.Callvirt, getFightZone), Instruction.Create(OpCodes.Br, haveFightZone),
                             noFollow, Instruction.Create(OpCodes.Call, vec2Zero),
                             haveFightZone, Instruction.Create(OpCodes.Ldfld, check.Fields.Single(f => f.Name == "scene_limit")),
                             Instruction.Create(OpCodes.Ldsfld, delta),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, check.Fields.Single(f => f.Name == "particles")),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, check.Fields.Single(f => f.Name == "raycast_timer")),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, check.Fields.Single(f => f.Name == "limit_y_top")),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, check.Fields.Single(f => f.Name == "nb_hits")),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, check.Fields.Single(f => f.Name == "old_count")),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, check.Fields.Single(f => f.Name == "wall_hit")),
                             Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfParticles", "RunLateUpdate")),
                             Instruction.Create(OpCodes.Brtrue, ret));
        Count("perf ParticleCheck.LateUpdate", 1);
        return 1;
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
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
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

    // PerfCache: the game's calls to Camera.main, LayerMask.NameToLayer(string) and
    // Camera.WorldToViewportPoint(Vector3) go to PerfCache. Any camera transform/projection write
    // invalidates the cached viewport parameters so mid-frame camera moves/zooms are seen immediately.
    static int HookEngineLookups(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        MethodReference camera = CompatMethod(module, "PerfCache", "MainCamera"), layer = CompatMethod(module, "PerfCache", "NameToLayer");
        MethodReference worldToVp = CompatMethod(module, "PerfCache", "WorldToViewportPoint");
        MethodReference invalidateVp = CompatMethod(module, "PerfCache", "InvalidateViewport");
        var camMovers = new HashSet<string> { "CameraFollowing", "CameraZoom", "CameraShake", "TrainShake", "GameManager" };
        var xfWrites = new HashSet<string> { "set_position", "set_localPosition", "set_rotation", "set_localRotation", "Translate" };
        var camWrites = new HashSet<string> { "set_orthographicSize", "set_aspect", "set_rect", "set_orthographic" };
        int cameras = 0, layers = 0, viewports = 0, invalidates = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
        {
            bool isCamMover = camMovers.Contains(OuterType(method.DeclaringType).Name);
            var invSites = new List<Instruction>();
            foreach (Instruction instruction in method.Body.Instructions)
            {
                if (instruction.OpCode == OpCodes.Call)
                {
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
                else if (instruction.OpCode == OpCodes.Callvirt)
                {
                    var called = instruction.Operand as MethodReference;
                    if (called == null) continue;
                    string decl = called.DeclaringType.FullName;
                    if (decl == "UnityEngine.Camera" && called.Name == "WorldToViewportPoint" &&
                        HasParameters(called, "UnityEngine.Vector3"))
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = worldToVp;
                        viewports++;
                    }
                    else if ((decl == "UnityEngine.Camera" && camWrites.Contains(called.Name)) ||
                             (isCamMover && decl == "UnityEngine.Transform" && xfWrites.Contains(called.Name)))
                    {
                        invSites.Add(instruction);
                    }
                }
            }
            if (invSites.Count > 0)
            {
                ILProcessor il = method.Body.GetILProcessor();
                foreach (Instruction site in invSites)
                    InsertAfter(il, site, Instruction.Create(OpCodes.Call, invalidateVp));
                invalidates += invSites.Count;
            }
        }
        Count("perf Camera.main reads", cameras);
        Count("perf LayerMask.NameToLayer calls", layers);
        Count("perf Camera.WorldToViewportPoint calls", viewports);
        Count("perf Camera viewport cache invalidations", invalidates);
        return cameras + layers + viewports + invalidates;
    }

    // PerfMenu (-mrb-menu-anim hidden pauses the Menu scene's hidden UI Animators): every GetComponent<Animator>(),
    // GetComponentInChildren<Animator>() and GetComponentInParent<Animator>() of the game, on a Component or a
    // GameObject, goes on with PerfMenu.Wake(animator), which resumes a paused Animator before the game's code uses
    // it (the game's Play and SetTrigger on a disabled Animator are lost) and returns it. Menu alone has 169.
    static int HookMenuAnimators(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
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
        // Also wake Menu's cached `animator` field before any state-changing call (SetTrigger, Play, etc.),
        // skipping read-only GetCurrentAnimatorStateInfo polls in Menu.Update so the settled root Animator stays paused.
        int rootWakes = 0;
        foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == menu).ToArray())
        {
            Instruction[] loads = method.Body.Instructions.Where(i =>
            {
                if (i.OpCode != OpCodes.Ldfld) return false;
                var field = i.Operand as FieldReference;
                if (field == null || field.Name != "animator" || field.DeclaringType.Name != "Menu") return false;
                // Scan forward a few instructions for the Animator call consuming this instance.
                Instruction cursor = i.Next;
                for (int step = 0; step < 6 && cursor != null; step++, cursor = cursor.Next)
                {
                    if (cursor.OpCode == OpCodes.Call || cursor.OpCode == OpCodes.Callvirt)
                    {
                        var called = cursor.Operand as MethodReference;
                        if (called != null && called.DeclaringType.FullName == "UnityEngine.Animator")
                            return called.Name != "GetCurrentAnimatorStateInfo" && called.Name != "IsInTransition";
                        break;
                    }
                }
                return false;
            }).ToArray();
            foreach (Instruction load in loads) InsertAfter(method.Body.GetILProcessor(), load, Instruction.Create(OpCodes.Call, wake));
            rootWakes += loads.Length;
        }
        if (rootWakes < 7) throw new InvalidOperationException("Menu: " + rootWakes + " Menu.animator write wakes, expected at least 7");
        // Also wake Menu's root Animator right before Menu's ExecuteEvents.Execute (submit/cancel) so serialized
        // UnityEvent Animator.SetTrigger calls in Menu.unity (SelectLevel -> DisplayPlayers, Options, Back, etc.)
        // never hit a paused root Animator.
        MethodReference wakeRoot = CompatMethod(module, "PerfMenu", "WakeRoot");
        int eventWakes = 0;
        foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == menu).ToArray())
        {
            Instruction[] execs = method.Body.Instructions.Where(i =>
            {
                if (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) return false;
                var called = i.Operand as MethodReference;
                return called != null && called.Name == "Execute" && called.DeclaringType.FullName == "UnityEngine.EventSystems.ExecuteEvents";
            }).ToArray();
            ILProcessor il = method.Body.GetILProcessor();
            foreach (Instruction exec in execs) il.InsertBefore(exec, Instruction.Create(OpCodes.Call, wakeRoot));
            eventWakes += execs.Length;
        }
        if (eventWakes < 2) throw new InvalidOperationException("Menu: " + eventWakes + " ExecuteEvents.Execute wakes, expected at least 2");
        Count("perf Menu GetComponent<Animator> wakes", inMenu);
        Count("perf Menu.animator root wakes", rootWakes);
        Count("perf Menu ExecuteEvents root wakes", eventWakes);
        Count("perf other GetComponent<Animator> wakes", count - inMenu);
        return count + rootWakes + eventWakes;
    }

    // PerfUi idle HUD animators (LifeGauge, Syringue, BloodMark, Score, Achievement):
    // - PlayerGUI.Refresh skips redundant work while life/max_life are unchanged and life_gauge_animator is idle-paused;
    // - PlayerGUI.SetPoison and PlayerGUI.background_animator reads wake the animator before use;
    // - Syringue, PlayerScore and Toolbox calls to Animator.SetBool/SetTrigger/Play/Rebind route through PerfUi so
    //   redundant SetBool("Hurry", false) / SetBool("Fill", false) polls don't wake a paused animator, while real
    //   changes wake it immediately.
    static int HookUiAnimators(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        int count = 0;
        MethodReference wake = CompatMethod(module, "PerfUi", "Wake");
        MethodReference skipRefresh = CompatMethod(module, "PerfUi", "SkipRefresh");
        MethodReference isActiveOrDriven = CompatMethod(module, "PerfUi", "IsActiveOrDriven");
        MethodReference setBool = CompatMethod(module, "PerfUi", "SetBool");
        MethodReference setTrigger = CompatMethod(module, "PerfUi", "SetTrigger");
        MethodReference play = CompatMethod(module, "PerfUi", "Play");
        MethodReference rebind = CompatMethod(module, "PerfUi", "Rebind");
        MethodReference isInitOrDriven = CompatMethod(module, "PerfUi", "IsInitializedOrDriven");

        TypeDefinition playerGui = GameType(module, "PlayerGUI");
        if (playerGui != null)
        {
            FieldDefinition lifeGauge = playerGui.Fields.Single(f => f.Name == "life_gauge_animator");
            FieldDefinition avatar = playerGui.Fields.Single(f => f.Name == "avatar_animator");
            MethodDefinition refresh = playerGui.Methods.Single(m => m.Name == "Refresh" && HasParameters(m, "System.Single", "System.Single") && m.HasBody);
            ReturnAtStartIf(refresh, OpCodes.Brtrue,
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldarg_1),
                            Instruction.Create(OpCodes.Ldarg_2),
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldfld, lifeGauge),
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldfld, avatar),
                            Instruction.Create(OpCodes.Call, skipRefresh));
            count++;
            MethodDefinition setPoison = playerGui.Methods.Single(m => m.Name == "SetPoison" && HasParameters(m, "System.Boolean") && m.HasBody);
            Prepend(setPoison,
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldfld, lifeGauge),
                    Instruction.Create(OpCodes.Call, wake),
                    Instruction.Create(OpCodes.Pop));
            count++;
            foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == playerGui).ToArray())
            {
                if (method.Name != "Refresh")
                {
                    Instruction[] loads = method.Body.Instructions.Where(i =>
                    {
                        if (i.OpCode != OpCodes.Ldfld) return false;
                        var f = i.Operand as FieldReference;
                        return f != null && (f.Name == "background_animator" || f.Name == "avatar_animator") && f.DeclaringType.Name == "PlayerGUI";
                    }).ToArray();
                    foreach (Instruction load in loads)
                        InsertAfter(method.Body.GetILProcessor(), load, Instruction.Create(OpCodes.Call, wake));
                    count += loads.Length;
                }
                // Route PlayerGUI's Behaviour.isActiveAndEnabled polls through PerfUi.IsActiveOrDriven so
                // SetBerserk's wait loop completes immediately when BloodMarkDriver owns background_animator.
                foreach (Instruction i in method.Body.Instructions)
                {
                    if ((i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                        Calls(i, "UnityEngine.Behaviour", "get_isActiveAndEnabled"))
                    {
                        i.OpCode = OpCodes.Call;
                        i.Operand = isActiveOrDriven;
                        count++;
                    }
                }
            }
        }

        var routed = new HashSet<string> { "Syringue", "PlayerScore", "Toolbox", "PlayerGUI" };
        foreach (MethodDefinition method in Bodies(module).Where(m => routed.Contains(OuterType(m.DeclaringType).Name)).ToArray())
        {
            string owner = OuterType(method.DeclaringType).Name;
            foreach (Instruction i in method.Body.Instructions)
            {
                if (i.OpCode != OpCodes.Call && i.OpCode != OpCodes.Callvirt) continue;
                var called = i.Operand as MethodReference;
                if (called == null || called.DeclaringType.FullName != "UnityEngine.Animator") continue;
                MethodReference target = null;
                if ((owner == "Syringue" || owner == "PlayerScore" || owner == "PlayerGUI") && called.Name == "SetBool" && HasParameters(called, "System.String", "System.Boolean"))
                    target = setBool;
                else if (owner == "Syringue" && called.Name == "SetTrigger" && HasParameters(called, "System.String"))
                    target = setTrigger;
                else if ((owner == "PlayerScore" || owner == "Toolbox") && called.Name == "Play" && HasParameters(called, "System.String"))
                    target = play;
                else if (owner == "PlayerScore" && called.Name == "Rebind" && called.Parameters.Count == 0)
                    target = rebind;
                else if (owner == "PlayerScore" && called.Name == "get_isInitialized" && called.Parameters.Count == 0)
                    target = isInitOrDriven;
                if (target != null)
                {
                    i.OpCode = OpCodes.Call;
                    i.Operand = target;
                    count++;
                }
            }
        }
        TypeDefinition playerScore = GameType(module, "PlayerScore");
        if (playerScore != null)
        {
            MethodDefinition setScore = playerScore.Methods.Single(m => m.Name == "SetScore" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition getScore = playerScore.Methods.Single(m => m.Name == "GetScore" && m.HasBody && m.Parameters.Count == 0);
            FieldDefinition scoreText = playerScore.Fields.Single(f => f.Name == "score_text");
            FieldDefinition grayText = playerScore.Fields.Single(f => f.Name == "score_gray_text");
            FieldDefinition nbChars = playerScore.Fields.Single(f => f.Name == "nb_chars");
            MethodReference setScoreText = CompatMethod(module, "PerfUi", "SetScoreText");
            Prepend(setScore,
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, scoreText),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, grayText),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, getScore),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, nbChars),
                    Instruction.Create(OpCodes.Call, setScoreText),
                    Instruction.Create(OpCodes.Ret));
            count++;
        }
        if (count < 15) throw new InvalidOperationException("HookUiAnimators: only " + count + " sites, expected at least 15");
        Count("perf UI idle animator wakes", count);
        return count;
    }

    // CinematicDialog UI clarity & performance (PerfUi.cs):
    // - Awake ends with PerfUi.OnDialogAwake(this.transform, this.skip_canvas) so CinematicText and SkipCanvas
    //   promote to native-resolution ScreenSpaceOverlay and SkipArrow's DialogArrow Animator is handed off on Frame 0.
    // - CheckSkipCanvas ends with PerfUi.PromoteDialogCanvas(this.skip_canvas) so SkipCanvas stays Overlay.
    // - Update routes RectTransform.set_anchoredPosition through PerfUi.SetDialogPosition to avoid dirtying the
    //   dialog's 4 nested LayoutGroups every frame when the speaker hasn't moved.
    static int HookDialogUi(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        TypeDefinition dialog = GameType(module, "CinematicDialog");
        if (dialog == null) return 0;
        FieldDefinition skipCanvas = dialog.Fields.SingleOrDefault(f => f.Name == "skip_canvas");
        MethodDefinition awake = dialog.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition checkSkip = dialog.Methods.SingleOrDefault(m => m.Name == "CheckSkipCanvas" && m.HasBody);
        MethodDefinition update = dialog.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
        if (skipCanvas == null || awake == null || checkSkip == null || update == null)
        {
            Count("perf CinematicDialog UI hooks", 0);
            return 0;
        }
        MethodReference onDialogAwake = CompatMethod(module, "PerfUi", "OnDialogAwake");
        MethodReference promoteCanvas = CompatMethod(module, "PerfUi", "PromoteDialogCanvas");
        MethodReference setDialogPos = CompatMethod(module, "PerfUi", "SetDialogPosition");
        MethodReference getTransform = Getter(module, dialog, "get_transform");

        int count = 0;
        foreach (Instruction ret in awake.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
        {
            InsertBeforeRetarget(awake, ret,
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Call, getTransform),
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Ldfld, skipCanvas),
                                 Instruction.Create(OpCodes.Call, onDialogAwake));
            count++;
        }
        ILProcessor checkIl = checkSkip.Body.GetILProcessor();
        foreach (Instruction call in checkSkip.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                                                                            Calls(i, "UnityEngine.Canvas", "set_worldCamera")).ToArray())
        {
            InsertAfter(checkIl, call,
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldfld, skipCanvas),
                        Instruction.Create(OpCodes.Call, promoteCanvas));
            count++;
        }
        int posSites = 0;
        foreach (Instruction call in update.Body.Instructions)
        {
            if (call.OpCode != OpCodes.Call && call.OpCode != OpCodes.Callvirt) continue;
            var target = call.Operand as MethodReference;
            if (target == null || target.Name != "set_anchoredPosition" ||
                target.DeclaringType.FullName != "UnityEngine.RectTransform" ||
                !HasParameters(target, "UnityEngine.Vector2"))
                continue;
            call.OpCode = OpCodes.Call;
            call.Operand = setDialogPos;
            posSites++;
            count++;
        }
        Count("perf CinematicDialog UI hooks", count);
        Count("perf CinematicDialog SetDialogPosition", posSites);
        return count;
    }

    // PerfAchievements (-mrb-ach-slide): Menu.BuildAchievementsList ends with
    //   PerfAchievements.Built(this.achievements, this.current_achievement_page);
    // and Menu.DoAchievementTransition (each frame of a left/right page slide) with
    //   PerfAchievements.Slide(this.achievements, this.current_achievement_page, this.transition);
    static int HookAchievementPages(ModuleDefinition module)
    {
        TypeDefinition menu = GameType(module, "Menu");
        if (menu == null) return 0;
        Func<string, FieldDefinition> field = name => menu.Fields.Single(f => f.Name == name && !f.IsStatic);
        FieldDefinition achievements = field("achievements"), page = field("current_achievement_page"), transition = field("transition");
        MethodReference built = CompatMethod(module, "PerfAchievements", "Built"), slide = CompatMethod(module, "PerfAchievements", "Slide");
        int count = BeforeRets(MenuMethod(menu, "BuildAchievementsList"), () => new[]
        {
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, achievements),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, page),
            Instruction.Create(OpCodes.Call, built),
        });
        count += BeforeRets(MenuMethod(menu, "DoAchievementTransition"), () => new[]
        {
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, achievements),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, page),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, transition),
            Instruction.Create(OpCodes.Call, slide),
        });
        Count("perf Menu achievements pages", count);
        return count;
    }

    // PerfCorpse (-mrb-corpse-rest): Corpse.FixedUpdate starts with
    //   if (PerfCorpse.SkipStep(this, this.ejected, this.slide_speed, this.ground_body)) return;
    // and Corpse.LateUpdate with
    //   if (PerfCorpse.SkipLate(this, this.sprite_renderer, this.ground_body)) return;
    static int HookCorpseRest(ModuleDefinition module)
    {
        TypeDefinition corpse = GameType(module, "Corpse");
        if (corpse == null) return 0;
        Func<string, FieldDefinition> field = name => corpse.Fields.Single(f => f.Name == name);
        ReturnAtStartIf(MenuMethod(corpse, "FixedUpdate"), OpCodes.Brtrue,
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("ejected")),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("slide_speed")),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("ground_body")),
                        Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCorpse", "SkipStep")));
        ReturnAtStartIf(MenuMethod(corpse, "LateUpdate"), OpCodes.Brtrue,
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("sprite_renderer")),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("ground_body")),
                        Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCorpse", "SkipLate")));
        Count("perf Corpse.FixedUpdate and LateUpdate", 2);
        return 2;
    }

    // PerfSpawn (what the game creates, for PerfLightList's sprite registry instead of FindObjectsOfType): every
    // Object.Instantiate of the game, any overload, generic or not, is followed by
    //   dup; call PerfSpawn.Instantiated(Object)
    // and every GameObject.AddComponent that can add a SpriteRenderer or a Light (AddComponent<SpriteRenderer>,
    // AddComponent<Light>, AddComponent(Type), AddComponent(string)) by
    //   dup; call PerfSpawn.Added(Component)
    // The value stays on the stack for the game's code as before.
    static int HookSpawns(ModuleDefinition module)
    {
        MethodReference instantiated = CompatMethod(module, "PerfSpawn", "Instantiated"), added = CompatMethod(module, "PerfSpawn", "Added");
        int instantiates = 0, adds = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
        {
            var sites = new List<Tuple<Instruction, MethodReference>>();
            foreach (Instruction instruction in method.Body.Instructions)
            {
                if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) continue;
                var called = instruction.Operand as MethodReference;
                if (called == null) continue;
                string type = called.DeclaringType.FullName;
                if (type == "UnityEngine.Object" && called.Name == "Instantiate" && called.ReturnType.MetadataType != MetadataType.Void)
                    sites.Add(Tuple.Create(instruction, instantiated));
                else if (type == "UnityEngine.GameObject" && called.Name == "AddComponent")
                {
                    var generic = called as GenericInstanceMethod;
                    if (generic != null)
                    {
                        string argument = generic.GenericArguments[0].FullName;
                        if (argument != "UnityEngine.SpriteRenderer" && argument != "UnityEngine.Light") continue;
                    }
                    sites.Add(Tuple.Create(instruction, added));
                }
            }
            foreach (var site in sites)
            {
                // A generic Instantiate<T> whose T is a generic parameter leaves a T on the stack, which takes a box to
                // pass as an Object; the game has none today.
                // (the reference's own return type reads !!0 whatever the argument: the argument is what tells)
                var generic = site.Item1.Operand as GenericInstanceMethod;
                if (generic != null && generic.GenericArguments[0].ContainsGenericParameter)
                    InsertAfter(method.Body.GetILProcessor(), site.Item1, Instruction.Create(OpCodes.Dup),
                                Instruction.Create(OpCodes.Box, generic.GenericArguments[0]), Instruction.Create(OpCodes.Call, site.Item2));
                else
                    InsertAfter(method.Body.GetILProcessor(), site.Item1, Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Call, site.Item2));
                if (site.Item2 == instantiated) instantiates++;
                else adds++;
            }
        }
        Count("perf Object.Instantiate spawns", instantiates);
        Count("perf GameObject.AddComponent spawns", adds);
        return instantiates + adds;
    }
}
