using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The crowd passes (MrbCompat PerfCrowd*, tools/compat/PerfCrowd*.cs; docs/perf.md "Crowds"). Off the PS Vita, or
// with the flags at "game", the game runs as shipped: each hook is one static bool read. Every field added to a game
// MonoBehaviour is NotSerialized.
partial class DowngradeAssemblies
{
    // GameManager.Awake and Toolbox.Awake start with PerfCrowd.Install() (the PC player runs no
    // RuntimeInitializeOnLoadMethod of MrbCompat; Install runs once).
    static int HookPerfCrowdInstall(ModuleDefinition module)
    {
        MethodReference install = CompatMethod(module, "PerfCrowd", "Install");
        int count = 0;
        foreach (string name in new[] { "GameManager", "Toolbox" })
        {
            TypeDefinition type = GameType(module, name);
            if (type == null) continue;
            Prepend(MenuMethod(type, "Awake"), Instruction.Create(OpCodes.Call, install));
            count++;
        }
        Count("crowd install", count);
        return count;
    }

    static FieldReference CrowdGate(ModuleDefinition module, string name)
    {
        TypeDefinition gateType;
        if (!compat.TryGetValue("MrbCompat.PerfCrowdGate", out gateType)) throw new InvalidOperationException("MrbCompat has no PerfCrowdGate");
        if (gateType.Methods.Any(m => m.IsConstructor && m.IsStatic)) throw new InvalidOperationException("PerfCrowdGate has a static constructor");
        return module.ImportReference(gateType.Fields.Single(f => f.Name == name));
    }

    // -mrb-anim-hash: every call in the game's code to an Animator method by parameter or state name, and to
    // AnimatorStateInfo.IsName, goes to PerfCrowdAnim with the number of its call site pushed last:
    //   anim.SetBool("Grounded", grounded)  ->  PerfCrowdAnim.SetBool(anim, "Grounded", grounded, <site>)
    //   anim_info.IsName("Idle")            ->  PerfCrowdAnim.IsName(ref anim_info, "Idle", <site>)
    static readonly Dictionary<string, string> AnimatorByName = new Dictionary<string, string>
    {
        { "UnityEngine.Animator::SetBool(System.String,System.Boolean)", "SetBool" },
        { "UnityEngine.Animator::SetFloat(System.String,System.Single)", "SetFloat" },
        { "UnityEngine.Animator::SetFloat(System.String,System.Single,System.Single,System.Single)", "SetFloatDamp" },
        { "UnityEngine.Animator::SetInteger(System.String,System.Int32)", "SetInteger" },
        { "UnityEngine.Animator::SetTrigger(System.String)", "SetTrigger" },
        { "UnityEngine.Animator::ResetTrigger(System.String)", "ResetTrigger" },
        { "UnityEngine.Animator::GetBool(System.String)", "GetBool" },
        { "UnityEngine.Animator::GetFloat(System.String)", "GetFloat" },
        { "UnityEngine.Animator::GetInteger(System.String)", "GetInteger" },
        { "UnityEngine.Animator::Play(System.String)", "Play" },
        { "UnityEngine.Animator::Play(System.String,System.Int32)", "PlayLayer" },
        { "UnityEngine.Animator::Play(System.String,System.Int32,System.Single)", "PlayAt" },
        { "UnityEngine.AnimatorStateInfo::IsName(System.String)", "IsName" },
    };

    static string CallKey(MethodReference method)
    {
        return method.DeclaringType.FullName + "::" + method.Name + "(" + string.Join(",", method.Parameters.Select(p => p.ParameterType.FullName).ToArray()) + ")";
    }

    static int HookAnimatorNames(ModuleDefinition module)
    {
        var helpers = new Dictionary<string, MethodReference>();
        foreach (string name in AnimatorByName.Values.Distinct()) helpers[name] = CompatMethod(module, "PerfCrowdAnim", name);
        MethodReference rebindHelper = CompatMethod(module, "PerfCrowdAnim", "Rebind");
        MethodReference ctrlHelper = CompatMethod(module, "PerfCrowdAnim", "SetController");
        int site = 0, rebindSites = 0, ctrlSites = 0;
        var byName = new Dictionary<string, int>();
        foreach (MethodDefinition method in Bodies(module).ToArray())
        {
            foreach (Instruction call in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray())
            {
                var called = (MethodReference)call.Operand;
                if (called.DeclaringType.FullName == "UnityEngine.Animator" && called.Name == "Rebind" && called.Parameters.Count == 0)
                {
                    if (call.Previous == null || call.Previous.OpCode.OpCodeType != OpCodeType.Prefix)
                    {
                        call.OpCode = OpCodes.Call;
                        call.Operand = rebindHelper;
                        rebindSites++;
                    }
                    continue;
                }
                if (called.DeclaringType.FullName == "UnityEngine.Animator" && called.Name == "set_runtimeAnimatorController" && called.Parameters.Count == 1)
                {
                    if (call.Previous == null || call.Previous.OpCode.OpCodeType != OpCodeType.Prefix)
                    {
                        call.OpCode = OpCodes.Call;
                        call.Operand = ctrlHelper;
                        ctrlSites++;
                    }
                    continue;
                }
                string helper;
                if (called.HasGenericParameters || !AnimatorByName.TryGetValue(CallKey(called), out helper)) continue;
                if (call.Previous != null && call.Previous.OpCode.OpCodeType == OpCodeType.Prefix) continue;
                InsertBeforeRetarget(method, call, Instruction.Create(OpCodes.Ldc_I4, site++));
                call.OpCode = OpCodes.Call;
                call.Operand = helpers[helper];
                int n;
                byName.TryGetValue(helper, out n);
                byName[helper] = n + 1;
            }
        }
        if (site >= 8192) throw new InvalidOperationException("anim-hash: " + site + " call sites, PerfCrowdAnim keeps 8192");
        foreach (KeyValuePair<string, int> entry in byName) Count("crowd anim-hash " + entry.Key, entry.Value);
        Count("crowd anim-hash Rebind", rebindSites);
        Count("crowd anim-hash SetController", ctrlSites);
        report.Add("crowd anim-hash: " + site + " call sites, " + rebindSites + " rebinds, " + ctrlSites + " controllers (" + string.Join(", ", byName.Select(e => e.Key + " " + e.Value).ToArray()) + ")");
        return site + rebindSites + ctrlSites;
    }

    // -mrb-weapon-rest: Weapon.FixedUpdate and Weapon.LateUpdate of a weapon at rest (PerfCrowdWeapon.cs).
    static int HookWeaponRest(ModuleDefinition module)
    {
        TypeDefinition weapon = GameType(module, "Weapon"), shadowMaker = GameType(module, "ShadowMaker");
        if (weapon == null || shadowMaker == null) return 0;
        FieldReference gate = CrowdGate(module, "Weapon");
        Func<string, FieldDefinition> field = name => weapon.Fields.Single(f => f.Name == name);
        FieldDefinition rest = AddCounter(module, weapon, "mrb_rest", module.TypeSystem.Int32);
        FieldDefinition late = AddCounter(module, weapon, "mrb_late", module.TypeSystem.Int32);
        var positions = new[] { "mrb_bx", "mrb_by", "mrb_gx", "mrb_gy" }.Select(n => AddCounter(module, weapon, n, module.TypeSystem.Single)).ToArray();
        MethodReference notQuiet = CompatMethod(module, "PerfPhysicsCrowd", "NotQuiet");

        // bool Weapon.MrbRest()
        var t = new QuietTest(module, weapon, "MrbRest", "weapon:");
        ILProcessor il = t.Il;
        TypeDefinition spring = t.Field("joint").FieldType.Resolve();
        foreach (string name in new[] { "joint", "ground_box", "body_rigidbody2D", "ground_box_rigidbody2D" }) t.NotNull(name);
        t.IsNull("owner");
        t.IsTrue("grounded");
        t.Load("joint"); il.Emit(OpCodes.Callvirt, Getter(module, spring, "get_enabled")); il.Emit(OpCodes.Brfalse, t.Fail("!joint.enabled"));
        t.Load("joint"); il.Emit(OpCodes.Callvirt, Getter(module, spring, "get_distance")); il.Emit(OpCodes.Ldc_R4, 0.02f); il.Emit(OpCodes.Bgt_Un, t.Fail("joint.distance"));
        t.IsFalse("bounce");
        t.IsFalse("ejected");
        FieldReference suction = module.ImportReference(module.GetType("BossMouth").Fields.Single(f => f.Name == "suction_characters_speed" && f.IsStatic));
        il.Emit(OpCodes.Ldsfld, suction); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bgt_Un, t.Fail("suction"));
        MethodDefinition quiet = t.Finish(notQuiet);

        // bool Weapon.MrbLateRest()
        var lt = new QuietTest(module, weapon, "MrbLateRest", "weapon-late:");
        foreach (string name in new[] { "shadow_maker", "sprite_renderer" }) lt.NotNull(name);
        lt.IsNull("owner");
        lt.IsTrue("grounded");
        lt.IsNull("weapon_light");
        lt.IsFalse("temp_material_smooth");
        MethodDefinition lateQuiet = lt.Finish(notQuiet);

        // Weapon.FixedUpdate
        MethodDefinition fixedUpdate = MenuMethod(weapon, "FixedUpdate");
        Instruction first = fixedUpdate.Body.Instructions[0];
        Instruction ret = fixedUpdate.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        var code = new List<Instruction>
        {
            Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, quiet),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("ground_box")),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("body_rigidbody2D")),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("ground_box_rigidbody2D")),
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, rest),
        };
        foreach (FieldDefinition p in positions) { code.Add(Instruction.Create(OpCodes.Ldarg_0)); code.Add(Instruction.Create(OpCodes.Ldflda, p)); }
        code.Add(Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdWeapon", "SkipStep")));
        code.Add(Instruction.Create(OpCodes.Brtrue, ret));
        Prepend(fixedUpdate, code.ToArray());

        // Weapon.LateUpdate
        MethodDefinition lateUpdate = MenuMethod(weapon, "LateUpdate");
        MethodDefinition sync = shadowMaker.Methods.Single(m => m.Name == "MrbSprite");
        MethodReference getSprite = Getter(module, field("sprite_renderer").FieldType.Resolve(), "get_sprite");
        first = lateUpdate.Body.Instructions[0];
        ret = lateUpdate.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        FieldDefinition groundedAnimation = field("grounded_animation");
        FieldReference animatedRenderer = module.ImportReference(groundedAnimation.FieldType.Resolve().Fields.Single(f => f.Name == "sprite_renderer"));
        var shadowSprite = new VariableDefinition(getSprite.ReturnType);
        lateUpdate.Body.Variables.Add(shadowSprite);
        Instruction noAnimation = Instruction.Create(OpCodes.Pop), animationDone = Instruction.Create(OpCodes.Ldarg_0);
        Prepend(lateUpdate,
                Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, rest),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, lateQuiet),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, groundedAnimation),
                // grounded_animation != null ? grounded_animation.sprite_renderer : null
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, groundedAnimation),
                Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Brfalse, noAnimation),
                Instruction.Create(OpCodes.Ldfld, animatedRenderer), Instruction.Create(OpCodes.Br, animationDone),
                noAnimation, Instruction.Create(OpCodes.Ldnull),
                animationDone, Instruction.Create(OpCodes.Ldfld, field("particle_system")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("sprite_renderer")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, late),
                Instruction.Create(OpCodes.Ldloca, shadowSprite),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdWeapon", "SkipLate")),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("shadow_maker")),
                Instruction.Create(OpCodes.Ldloc, shadowSprite),
                Instruction.Create(OpCodes.Callvirt, sync),
                Instruction.Create(OpCodes.Br, ret));
        Count("crowd Weapon.FixedUpdate rest hook", 1);
        Count("crowd Weapon.LateUpdate rest hook", 1);
        // Weapon.CheckBottom calls GetComponent<Rigidbody2D>() every step even though body_rigidbody2D is cached.
        int cachedRb = 0;
        MethodDefinition checkBottom = weapon.Methods.Single(m => m.Name == "CheckBottom" && m.HasBody && m.Parameters.Count == 0);
        FieldDefinition bodyRb = field("body_rigidbody2D");
        foreach (Instruction call in checkBottom.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray())
        {
            var generic = call.Operand as GenericInstanceMethod;
            if (generic == null || generic.Name != "GetComponent" || generic.Parameters.Count != 0 || generic.GenericArguments.Count != 1 ||
                generic.GenericArguments[0].FullName != "UnityEngine.Rigidbody2D") continue;
            call.OpCode = OpCodes.Ldfld;
            call.Operand = bodyRb;
            cachedRb++;
        }
        Count("crowd Weapon.CheckBottom cached body_rigidbody2D", cachedRb);
        // Weapon.UpdateBoxes checks `base.transform.parent.name == "ActionPoint"` every fixed step for every held
        // weapon, allocating a managed string from C++ UTF-8 each time. Replace with PerfCrowd.IsActionPoint(parent).
        int actionPointCached = 0;
        MethodDefinition updateBoxes = weapon.Methods.Single(m => m.Name == "UpdateBoxes" && m.HasBody && m.Parameters.Count == 0);
        MethodReference isActionPoint = CompatMethod(module, "PerfCrowd", "IsActionPoint");
        foreach (Instruction call in updateBoxes.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && Calls(i, "UnityEngine.Object", "get_name")).ToArray())
        {
            if (call.Next != null && call.Next.OpCode == OpCodes.Ldstr && (string)call.Next.Operand == "ActionPoint" &&
                call.Next.Next != null && Calls(call.Next.Next, "System.String", "op_Equality"))
            {
                ILProcessor apIl = updateBoxes.Body.GetILProcessor();
                Instruction ldstr = call.Next;
                Instruction eq = ldstr.Next;
                call.OpCode = OpCodes.Call;
                call.Operand = isActionPoint;
                apIl.Remove(ldstr);
                apIl.Remove(eq);
                actionPointCached++;
            }
        }
        Count("crowd Weapon.UpdateBoxes cached ActionPoint", actionPointCached);
        return 2 + cachedRb + actionPointCached;
    }

    // Character.Update & Character.LateUpdate hot-path trims (runs before HookAnimatorNames so inserted IsName gets hashed):
    // 1. Character.Update rustine 4/5: gate grounded&&...&&!anim.IsInTransition(0) on (throwing != 0 || catched_back) so
    //    every idle/walking character skips the native Animator.IsInTransition(0) call on 99.9% of frames.
    // 2. Character.Update rustine 8: check anim_info.IsName("Ejected") before body_rigidbody2D.velocity == Vector2.zero
    //    so grounded characters skip the native Rigidbody2D.get_velocity call on 99% of frames.
    // 3. Character.LateUpdate: replace base.transform.rotation.eulerAngles.z == 180f with PerfCrowd.IsFlipped180Z(transform)
    //    to skip Quaternion->Euler trig math on the 99.9% of frames with identity rotation.
    static int HookCharacterHotPaths(ModuleDefinition module)
    {
        TypeDefinition character = GameType(module, "Character");
        if (character == null) return 0;
        int patched = 0;

        // 1 & 2: Character.Update
        MethodDefinition upd = MenuMethod(character, "Update");
        if (upd != null)
        {
            FieldDefinition groundedF = character.Fields.Single(f => f.Name == "grounded");
            FieldDefinition throwingF = character.Fields.Single(f => f.Name == "throwing");
            FieldDefinition catchedBackF = character.Fields.Single(f => f.Name == "catched_back");
            FieldDefinition bodyRbF = character.Fields.Single(f => f.Name == "body_rigidbody2D");
            FieldDefinition animInfoF = character.Fields.Single(f => f.Name == "anim_info");

            // Rustine 4/5: find `ldstr "rustine 4 : "` then walk backwards to the `ldarg.0; ldfld grounded; brfalse <after>`
            // that guards the whole block containing both rustine 4 (throwing != 0) and rustine 5 (catched_back).
            Instruction r4 = upd.Body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "rustine 4 : ");
            if (r4 != null)
            {
                Instruction guardStart = null;
                Instruction skipTarget = null;
                for (Instruction cur = r4.Previous; cur != null; cur = cur.Previous)
                {
                    if (cur.OpCode == OpCodes.Ldfld && cur.Operand == groundedF &&
                        cur.Previous != null && cur.Previous.OpCode == OpCodes.Ldarg_0 &&
                        cur.Next != null && (cur.Next.OpCode == OpCodes.Brfalse || cur.Next.OpCode == OpCodes.Brfalse_S))
                    {
                        guardStart = cur.Previous;
                        skipTarget = (Instruction)cur.Next.Operand;
                        break;
                    }
                }
                if (guardStart != null && skipTarget != null)
                {
                    InsertBeforeRetarget(upd, guardStart,
                                         Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, throwingF), Instruction.Create(OpCodes.Brtrue, guardStart),
                                         Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, catchedBackF), Instruction.Create(OpCodes.Brfalse, skipTarget));
                    Count("crowd Character.Update rustine4/5 gate", 1);
                    patched++;
                }
            }

            // Rustine 8: find `ldstr "rustine 8"`, then walk backwards to `ldarg.0; ldfld body_rigidbody2D; callvirt get_velocity`
            // and insert `if (!anim_info.IsName("Ejected")) goto skipTarget;` right before it.
            Instruction r8 = upd.Body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "rustine 8");
            if (r8 != null)
            {
                Instruction velLoad = null;
                Instruction skipTarget = null;
                MethodReference isNameMethod = null;
                for (Instruction cur = r8.Previous; cur != null; cur = cur.Previous)
                {
                    if (isNameMethod == null && (cur.OpCode == OpCodes.Call || cur.OpCode == OpCodes.Callvirt) && Calls(cur, "UnityEngine.AnimatorStateInfo", "IsName"))
                        isNameMethod = (MethodReference)cur.Operand;
                    if (cur.OpCode == OpCodes.Ldfld && cur.Operand == bodyRbF &&
                        cur.Previous != null && cur.Previous.OpCode == OpCodes.Ldarg_0 &&
                        cur.Next != null && Calls(cur.Next, "UnityEngine.Rigidbody2D", "get_velocity"))
                    {
                        velLoad = cur.Previous;
                        // Find the brfalse right after Vector2.op_Equality(velocity, Vector2.zero)
                        for (Instruction fwd = cur.Next; fwd != null && fwd != r8; fwd = fwd.Next)
                        {
                            if (fwd.OpCode == OpCodes.Brfalse || fwd.OpCode == OpCodes.Brfalse_S)
                            {
                                skipTarget = (Instruction)fwd.Operand;
                                break;
                            }
                        }
                        break;
                    }
                }
                if (velLoad != null && skipTarget != null && isNameMethod != null)
                {
                    InsertBeforeRetarget(upd, velLoad,
                                         Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, animInfoF),
                                         Instruction.Create(OpCodes.Ldstr, "Ejected"),
                                         Instruction.Create(OpCodes.Call, isNameMethod),
                                         Instruction.Create(OpCodes.Brfalse, skipTarget));
                    Count("crowd Character.Update rustine8 Ejected-first", 1);
                    patched++;
                }
            }
        }

        // 3: Character.LateUpdate: base.transform.rotation.eulerAngles.z == 180f -> PerfCrowd.IsFlipped180Z(base.transform)
        MethodDefinition late = MenuMethod(character, "LateUpdate");
        if (late != null)
        {
            MethodReference isFlipped = CompatMethod(module, "PerfCrowd", "IsFlipped180Z");
            foreach (Instruction ldc in late.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 180f).ToArray())
            {
                // Expect: ... get_transform -> get_rotation -> (stloc/ldloca) -> get_eulerAngles -> (stloc/ldloca) -> ldfld z -> ldc.r4 180 -> bne.un <target>
                Instruction br = ldc.Next;
                if (br == null || (br.OpCode != OpCodes.Bne_Un && br.OpCode != OpCodes.Bne_Un_S)) continue;
                Instruction zFld = ldc.Previous;
                if (zFld == null || zFld.OpCode != OpCodes.Ldfld || ((FieldReference)zFld.Operand).Name != "z") continue;
                Instruction getRot = null;
                int back = 0;
                for (Instruction cur = zFld.Previous; cur != null && back < 10; cur = cur.Previous, back++)
                {
                    if ((cur.OpCode == OpCodes.Call || cur.OpCode == OpCodes.Callvirt) && Calls(cur, "UnityEngine.Transform", "get_rotation"))
                    {
                        getRot = cur;
                        break;
                    }
                }
                if (getRot == null) continue;
                ILProcessor il = late.Body.GetILProcessor();
                // Replace get_rotation..ldc.r4 180 with Call IsFlipped180Z, and change bne.un -> brfalse.
                getRot.OpCode = OpCodes.Call;
                getRot.Operand = isFlipped;
                Instruction curDel = getRot.Next;
                while (curDel != null && curDel != br)
                {
                    Instruction nextDel = curDel.Next;
                    il.Remove(curDel);
                    curDel = nextDel;
                }
                br.OpCode = br.OpCode == OpCodes.Bne_Un_S ? OpCodes.Brfalse_S : OpCodes.Brfalse;
                Count("crowd Character.LateUpdate IsFlipped180Z", 1);
                patched++;
            }
        }
        return patched;
    }

    // -mrb-xf-same (PerfCrowdXf.cs): the transform writes of Character and the types derived from it, Weapon,
    // ShadowMaker and Corpse go to PerfCrowdXf, which skips a value the transform already has.
    static readonly Dictionary<string, string> TransformSetters = new Dictionary<string, string>
    {
        { "set_position", "SetPosition" }, { "set_localPosition", "SetLocalPosition" }, { "set_localScale", "SetLocalScale" },
        { "set_rotation", "SetRotation" }, { "set_localRotation", "SetLocalRotation" },
    };

    static bool IsCharacterType(ModuleDefinition module, TypeDefinition type)
    {
        TypeDefinition character = module.GetType("Character");
        for (TypeDefinition at = type; at != null; at = at.BaseType != null && at.BaseType.Scope == module ? at.BaseType.Resolve() : null)
            if (at == character) return true;
        return false;
    }

    static int HookSameTransformWrites(ModuleDefinition module)
    {
        var helpers = TransformSetters.ToDictionary(e => e.Key, e => CompatMethod(module, "PerfCrowdXf", e.Value));
        var owners = new HashSet<string> { "Weapon", "ShadowMaker", "Corpse", "AnimatedSprite", "SpawnCheckpoint" };
        MethodReference setSprite = CompatMethod(module, "PerfCrowdXf", "SetSprite");
        MethodReference setVelocity = CompatMethod(module, "PerfCrowdXf", "SetVelocity");
        MethodReference setSortingOrder = CompatMethod(module, "PerfCrowdXf", "SetSortingOrder");
        MethodReference setFlipX = CompatMethod(module, "PerfCrowdXf", "SetFlipX");
        MethodReference setCanvasOrder = CompatMethod(module, "PerfCrowdXf", "SetCanvasSortingOrder");
        var byType = new Dictionary<string, int>();
        foreach (TypeDefinition type in AllTypes(module.Types).ToArray())
        {
            TypeDefinition outer = OuterType(type);
            if (!owners.Contains(outer.Name) && !IsCharacterType(module, outer)) continue;
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                foreach (Instruction call in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt))
                {
                    var called = (MethodReference)call.Operand;
                    MethodReference helper;
                    if (called.DeclaringType.FullName == "UnityEngine.SpriteRenderer" && called.Name == "set_sprite") helper = setSprite;
                    else if (called.DeclaringType.FullName == "UnityEngine.SpriteRenderer" && called.Name == "set_flipX" && called.Parameters.Count == 1) helper = setFlipX;
                    else if (called.DeclaringType.FullName == "UnityEngine.Renderer" && called.Name == "set_sortingOrder" && called.Parameters.Count == 1) helper = setSortingOrder;
                    else if (called.DeclaringType.FullName == "UnityEngine.Canvas" && called.Name == "set_sortingOrder" && called.Parameters.Count == 1) helper = setCanvasOrder;
                    else if (called.DeclaringType.FullName == "UnityEngine.Rigidbody2D" && called.Name == "set_velocity" && called.Parameters.Count == 1) helper = setVelocity;
                    else if (outer.Name == "AnimatedSprite" || called.DeclaringType.FullName != "UnityEngine.Transform" || called.Parameters.Count != 1 ||
                             !helpers.TryGetValue(called.Name, out helper)) continue;
                    if (call.Previous != null && call.Previous.OpCode.OpCodeType == OpCodeType.Prefix) continue;
                    call.OpCode = OpCodes.Call;
                    call.Operand = helper;
                    int n;
                    byType.TryGetValue(outer.Name, out n);
                    byType[outer.Name] = n + 1;
                }
        }
        int sites = byType.Values.Sum();
        Count("crowd xf-same transform writes", sites);
        report.Add("crowd xf-same: " + sites + " transform writes (" + string.Join(", ", byType.Select(e => e.Key + " " + e.Value).ToArray()) + ")");
        return sites;
    }

    // -mrb-cast-reuse (PerfCrowdCast.cs): Character.FixedUpdate's two Physics2D.LinecastNonAlloc calls into
    // security_hits become PerfCrowdCast.Security(start, end, security_hits, mask, ref mrb_s<k>x, ref mrb_s<k>y,
    // ref mrb_s<k>t, ref mrb_s<k>n), k the site.
    static int HookSecurityCasts(ModuleDefinition module)
    {
        TypeDefinition character = GameType(module, "Character");
        if (character == null) return 0;
        MethodDefinition fixedUpdate = MenuMethod(character, "FixedUpdate");
        FieldDefinition hits = character.Fields.Single(f => f.Name == "security_hits");
        MethodReference reuse = CompatMethod(module, "PerfCrowdCast", "Security");
        int site = 0;
        foreach (Instruction call in fixedUpdate.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                                                                               Calls(i, "UnityEngine.Physics2D", "LinecastNonAlloc")).ToArray())
        {
            // The results argument is security_hits, loaded within the 20 instructions before the call (the physics
            // profile's Begin sits between them and the call).
            bool security = false;
            int back = 0;
            for (Instruction at = call.Previous; at != null && back++ < 20 && !Calls(at, "UnityEngine.Physics2D", "LinecastNonAlloc"); at = at.Previous)
                if (at.OpCode == OpCodes.Ldfld && ((FieldReference)at.Operand).Resolve() == hits) { security = true; break; }
            if (!security || ((MethodReference)call.Operand).Parameters.Count != 4) continue;
            var fields = new[] { "x", "y", "t" }.Select(a => AddCounter(module, character, "mrb_s" + site + a, module.TypeSystem.Single)).ToList();
            fields.Add(AddCounter(module, character, "mrb_s" + site + "n", module.TypeSystem.Int32));
            var pushes = new List<Instruction>();
            foreach (FieldDefinition f in fields) { pushes.Add(Instruction.Create(OpCodes.Ldarg_0)); pushes.Add(Instruction.Create(OpCodes.Ldflda, f)); }
            InsertBeforeRetarget(fixedUpdate, call, pushes.ToArray());
            call.OpCode = OpCodes.Call;
            call.Operand = reuse;
            site++;
        }
        if (site != 2) throw new InvalidOperationException("cast-reuse: " + site + " security linecasts in Character.FixedUpdate, expected 2");
        Count("crowd cast-reuse security linecasts", site);
        return site;
    }

    // -mrb-wall-cast (PerfCrowdWall.cs): every Physics2D.LinecastNonAlloc(Vector2, Vector2, RaycastHit2D[], int) left in
    // the game's code (after HookSecurityCasts, whose two calls PerfCrowdCast makes through the same helper) becomes
    // PerfCrowdWall.Linecast with the same arguments.
    static int HookWallCasts(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        MethodReference helper = CompatMethod(module, "PerfCrowdWall", "Linecast");
        int sites = 0;
        var byType = new Dictionary<string, int>();
        foreach (MethodDefinition method in Bodies(module).ToArray())
            foreach (Instruction call in method.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                                                                              Calls(i, "UnityEngine.Physics2D", "LinecastNonAlloc")).ToArray())
            {
                if (!HasParameters((MethodReference)call.Operand, "UnityEngine.Vector2", "UnityEngine.Vector2", "UnityEngine.RaycastHit2D[]", "System.Int32")) continue;
                if (call.Previous != null && call.Previous.OpCode.OpCodeType == OpCodeType.Prefix) continue;
                call.OpCode = OpCodes.Call;
                call.Operand = helper;
                sites++;
                string owner = OuterType(method.DeclaringType).Name;
                int n;
                byType.TryGetValue(owner, out n);
                byType[owner] = n + 1;
            }
        if (sites < 25) throw new InvalidOperationException("wall-cast: " + sites + " LinecastNonAlloc calls with a layer mask, expected 30 or so");
        MethodReference boxHelper = CompatMethod(module, "PerfCrowdWall", "BoxCast");
        int boxSites = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
            foreach (Instruction call in method.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                                                                              Calls(i, "UnityEngine.Physics2D", "BoxCastNonAlloc")).ToArray())
            {
                if (!HasParameters((MethodReference)call.Operand, "UnityEngine.Vector2", "UnityEngine.Vector2", "System.Single", "UnityEngine.Vector2",
                                   "UnityEngine.RaycastHit2D[]", "System.Single", "System.Int32")) continue;
                if (call.Previous != null && call.Previous.OpCode.OpCodeType == OpCodeType.Prefix) continue;
                call.OpCode = OpCodes.Call;
                call.Operand = boxHelper;
                boxSites++;
            }
        Count("crowd wall-cast linecasts", sites);
        Count("crowd wall-cast boxcasts", boxSites);
        // Replace allocating Physics2D.LinecastAll in Enemy.DetectTarget and OverlapAreaAll in DetectCloseEnemies/DetectSquad.
        int allSites = 0, overlapSites = 0;
        TypeDefinition enemyType = GameType(module, "Enemy");
        if (enemyType != null)
        {
            MethodReference allHelper = CompatMethod(module, "PerfCrowdWall", "LinecastAll");
            MethodDefinition detect = enemyType.Methods.SingleOrDefault(m => m.Name == "DetectTarget" && m.HasBody && m.Parameters.Count == 0);
            if (detect != null)
                foreach (Instruction call in detect.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                                                                                  Calls(i, "UnityEngine.Physics2D", "LinecastAll")).ToArray())
                {
                    if (!HasParameters((MethodReference)call.Operand, "UnityEngine.Vector2", "UnityEngine.Vector2", "System.Int32")) continue;
                    call.OpCode = OpCodes.Call;
                    call.Operand = allHelper;
                    allSites++;
                }
            MethodReference overlapHelper = CompatMethod(module, "PerfCrowdWall", "OverlapAreaAll");
            foreach (MethodDefinition m in enemyType.Methods.Where(m => m.HasBody && (m.Name == "DetectCloseEnemies" || m.Name == "DetectSquad")))
                foreach (Instruction call in m.Body.Instructions.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                                                                             Calls(i, "UnityEngine.Physics2D", "OverlapAreaAll")).ToArray())
                {
                    if (!HasParameters((MethodReference)call.Operand, "UnityEngine.Vector2", "UnityEngine.Vector2", "System.Int32")) continue;
                    call.OpCode = OpCodes.Call;
                    call.Operand = overlapHelper;
                    overlapSites++;
                }
        }
        Count("crowd wall-cast DetectTarget LinecastAll", allSites);
        Count("crowd wall-cast Enemy OverlapAreaAll", overlapSites);
        report.Add("crowd wall-cast: " + sites + " linecasts, " + boxSites + " boxcasts, " + allSites + " detect-all, " + overlapSites + " overlap-all (" + string.Join(", ", byType.Select(e => e.Key + " " + e.Value).ToArray()) + ")");
        return sites + boxSites + allSites + overlapSites;
    }

    // -mrb-enemy-count (PerfCrowdEnemies.cs): in GameManager.GetEnemiesObject and GetBerserksObject,
    //   parent.GetComponentInChildren<Enemy>()  ->  (Enemy)PerfCrowdEnemies.EnemyIn(parent, typeof(Enemy))
    static int HookEnemyCount(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "GameManager"), enemy = GameType(module, "Enemy");
        if (manager == null || enemy == null) return 0;
        MethodReference helper = CompatMethod(module, "PerfCrowdEnemies", "EnemyIn");
        MethodReference findTag = CompatMethod(module, "PerfCrowdEnemies", "FindByTag");
        // Type.GetTypeFromHandle(RuntimeTypeHandle) in the game's own corlib (typeof(Enemy)).
        var systemType = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
        var handleType = new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary, true);
        var typeFromHandle = new MethodReference("GetTypeFromHandle", systemType, systemType) { HasThis = false };
        typeFromHandle.Parameters.Add(new ParameterDefinition(handleType));
        int sites = 0, tagSites = 0;
        foreach (string name in new[] { "GetEnemiesObject", "GetBerserksObject" })
        {
            MethodDefinition method = manager.Methods.Single(m => m.Name == name && m.HasBody && m.Parameters.Count == 0);
            foreach (Instruction call in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray())
            {
                if (Calls(call, "UnityEngine.GameObject", "FindGameObjectsWithTag"))
                {
                    call.OpCode = OpCodes.Call;
                    call.Operand = findTag;
                    tagSites++;
                    continue;
                }
                if (!Calls(call, "UnityEngine.Component", "GetComponentInChildren")) continue;
                var generic = call.Operand as GenericInstanceMethod;
                if (generic == null || generic.Parameters.Count != 0 || generic.GenericArguments.Count != 1 || generic.GenericArguments[0].Resolve() != enemy) continue;
                ILProcessor il = method.Body.GetILProcessor();
                InsertBeforeRetarget(method, call, Instruction.Create(OpCodes.Ldtoken, module.ImportReference(enemy)), Instruction.Create(OpCodes.Call, typeFromHandle));
                call.OpCode = OpCodes.Call;
                call.Operand = helper;
                il.InsertAfter(call, Instruction.Create(OpCodes.Castclass, module.ImportReference(enemy)));
                sites++;
            }
        }
        if (sites != 2) throw new InvalidOperationException("enemy-count: " + sites + " GetComponentInChildren<Enemy> calls in GetEnemiesObject/GetBerserksObject, expected 2");
        MethodDefinition forceCheck = manager.Methods.Single(m => m.Name == "ForceCheckEnemies" && m.HasBody && m.Parameters.Count == 0);
        FieldDefinition enemiesField = manager.Fields.Single(f => f.Name == "enemies" && f.IsStatic);
        ReturnAtStartIf(forceCheck, OpCodes.Brtrue,
                        Instruction.Create(OpCodes.Ldsfld, enemiesField),
                        Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdEnemies", "SkipForceCheck")));
        Count("crowd enemy-count GetComponentInChildren<Enemy> calls", sites);
        Count("crowd enemy-count FindGameObjectsWithTag calls", tagSites);
        Count("crowd enemy-count ForceCheckEnemies throttle", 1);
        return sites + tagSites + 1;
    }

    // -mrb-enemy-count (PerfCrowdEnemies.cs): cache repeated hierarchy walks and tag scans inside Enemy.FindTargets,
    // Enemy.UpdateTargets(bool) and Enemy.DetectTarget (O(N^2) per riot crowd in Levels 2-2, 8-3, etc.).
    static int HookEnemyTargets(ModuleDefinition module)
    {
        TypeDefinition enemy = GameType(module, "Enemy"), character = GameType(module, "Character"), player = GameType(module, "Player");
        if (enemy == null || character == null || player == null) return 0;
        MethodReference enemyIn = CompatMethod(module, "PerfCrowdEnemies", "EnemyIn");
        MethodReference charIn = CompatMethod(module, "PerfCrowdEnemies", "CharacterIn");
        MethodReference charInGo = CompatMethod(module, "PerfCrowdEnemies", "CharacterInGo");
        MethodReference playerIn = CompatMethod(module, "PerfCrowdEnemies", "PlayerIn");
        MethodReference findTag = CompatMethod(module, "PerfCrowdEnemies", "FindByTag");
        MethodReference findChild = CompatMethod(module, "PerfPhysicsCrowd", "FindChild");
        var systemType = new TypeReference("System", "Type", module, module.TypeSystem.CoreLibrary);
        var handleType = new TypeReference("System", "RuntimeTypeHandle", module, module.TypeSystem.CoreLibrary, true);
        var typeFromHandle = new MethodReference("GetTypeFromHandle", systemType, systemType) { HasThis = false };
        typeFromHandle.Parameters.Add(new ParameterDefinition(handleType));
        int compSites = 0, tagSites = 0, childSites = 0;
        var targets = enemy.Methods.Where(m => m.HasBody && (m.Name == "FindTargets" || m.Name == "UpdateTargets" || m.Name == "DetectTarget" || m.Name == "DetectSquad")).ToArray();
        foreach (MethodDefinition method in targets)
        {
            ILProcessor il = method.Body.GetILProcessor();
            foreach (Instruction call in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray())
            {
                if (Calls(call, "UnityEngine.GameObject", "FindGameObjectsWithTag"))
                {
                    call.OpCode = OpCodes.Call;
                    call.Operand = findTag;
                    tagSites++;
                    continue;
                }
                if (Calls(call, "UnityEngine.Transform", "FindChild") || Calls(call, "UnityEngine.Transform", "Find"))
                {
                    if (((MethodReference)call.Operand).Parameters.Count == 1)
                    {
                        call.OpCode = OpCodes.Call;
                        call.Operand = findChild;
                        childSites++;
                    }
                    continue;
                }
                var generic = call.Operand as GenericInstanceMethod;
                if (generic == null || generic.Name != "GetComponentInChildren" || generic.Parameters.Count != 0 || generic.GenericArguments.Count != 1) continue;
                TypeDefinition arg = generic.GenericArguments[0].Resolve();
                string decl = generic.DeclaringType.FullName;
                MethodReference helper = null;
                if (decl == "UnityEngine.Component")
                {
                    if (arg == enemy) helper = enemyIn;
                    else if (arg == character) helper = charIn;
                    else if (arg == player) helper = playerIn;
                }
                else if (decl == "UnityEngine.GameObject" && arg == character)
                {
                    helper = charInGo;
                }
                if (helper == null) continue;
                InsertBeforeRetarget(method, call, Instruction.Create(OpCodes.Ldtoken, module.ImportReference(arg)), Instruction.Create(OpCodes.Call, typeFromHandle));
                call.OpCode = OpCodes.Call;
                call.Operand = helper;
                il.InsertAfter(call, Instruction.Create(OpCodes.Castclass, module.ImportReference(arg)));
                compSites++;
            }
        }
        if (compSites < 8 || tagSites < 6 || childSites < 2)
            throw new InvalidOperationException("enemy-targets: comp=" + compSites + " tag=" + tagSites + " child=" + childSites + ", expected >= 8/6/2");
        Count("crowd enemy-targets GetComponentInChildren calls", compSites);
        Count("crowd enemy-targets FindGameObjectsWithTag calls", tagSites);
        Count("crowd enemy-targets FindChild calls", childSites);
        report.Add("crowd enemy-targets: comp=" + compSites + ", tag=" + tagSites + ", child=" + childSites);
        return compSites + tagSites + childSites;
    }

    // -mrb-crowd-shadows (PerfCrowdShadow.cs): ShadowMaker.Animate and ShadowMaker.MrbSprite (added by
    // HookCharacterLateUpdate) start with
    //   if (PerfCrowdGate.Shadow && PerfCrowdShadow.Animate|Sprite(...)) return;
    // ShadowMaker.Animate also checks PerfCrowdShadow.FastAnimate (gated by PerfCrowdGate.Xf) to skip
    // flipX/Math.Round/Euler/localPosition/localRotation/localScale when transform inputs are unchanged.
    static int HookShadows(ModuleDefinition module)
    {
        TypeDefinition shadowMaker = GameType(module, "ShadowMaker");
        if (shadowMaker == null) return 0;
        FieldReference gate = CrowdGate(module, "Shadow");
        FieldReference xfGate = CrowdGate(module, "Xf");
        FieldDefinition hidden = AddCounter(module, shadowMaker, "mrb_hide", module.TypeSystem.Int32);
        FieldDefinition scache = shadowMaker.Fields.SingleOrDefault(f => f.Name == "mrb_scache")
                                 ?? AddCounter(module, shadowMaker, "mrb_scache", module.TypeSystem.Object);
        Func<string, FieldDefinition> field = name => shadowMaker.Fields.Single(f => f.Name == name);
        int count = 0;
        // Invalidate FastAnimate cache whenever Init or ChangeReflection reconfigures the shadow.
        foreach (string resetName in new[] { "Init", "ChangeReflection" })
        {
            MethodDefinition rm = shadowMaker.Methods.Single(m => m.Name == resetName && m.HasBody);
            Prepend(rm, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldnull), Instruction.Create(OpCodes.Stfld, scache));
            count++;
        }
        // ShadowMaker.Animate: FastAnimate first (runs after the Shadow hide check prepended next).
        {
            MethodDefinition animate = shadowMaker.Methods.Single(m => m.Name == "Animate" && m.HasBody);
            Instruction first = animate.Body.Instructions[0];
            Instruction ret = animate.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            Prepend(animate,
                    Instruction.Create(OpCodes.Ldsfld, xfGate), Instruction.Create(OpCodes.Brfalse, first),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("sprite_renderer")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("reflection_renderer")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("shadow_type")),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Ldarg_2),
                    Instruction.Create(OpCodes.Ldarg_3),
                    Instruction.Create(OpCodes.Ldarg_S, animate.Parameters[3]),
                    Instruction.Create(OpCodes.Ldarg_S, animate.Parameters[4]),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, scache),
                    Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdShadow", "FastAnimate")),
                    Instruction.Create(OpCodes.Brtrue, ret));
            Instruction afterHide = animate.Body.Instructions[0];
            Prepend(animate,
                    Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, afterHide),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("sprite_renderer")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("reflection_renderer")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("shadow_type")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, hidden),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, scache),
                    Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdShadow", "Animate")),
                    Instruction.Create(OpCodes.Brtrue, ret));
            count += 2;
        }
        // ShadowMaker.MrbSprite: Shadow hide check.
        {
            MethodDefinition mrbSprite = shadowMaker.Methods.Single(m => m.Name == "MrbSprite" && m.HasBody);
            Instruction first = mrbSprite.Body.Instructions[0];
            Instruction ret = mrbSprite.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            Prepend(mrbSprite,
                    Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("sprite_renderer")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("reflection_renderer")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("shadow_type")),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, hidden),
                    Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdShadow", "Sprite")),
                    Instruction.Create(OpCodes.Brtrue, ret));
            count++;
        }
        // Character.LateUpdate starts with: if (PerfCrowdGate.Shadow) PerfCrowdShadow.CountCharacter(this, current_life);
        // (before the physics agent's idle gate, so an idle character counts in the frames its LateUpdate is skipped).
        TypeDefinition characterType = GameType(module, "Character");
        MethodDefinition late = MenuMethod(characterType, "LateUpdate");
        Instruction lateFirst = late.Body.Instructions[0];
        Prepend(late,
                Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, lateFirst),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, characterType.Fields.Single(f => f.Name == "current_life")),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfCrowdShadow", "CountCharacter")));
        count++;
        int character = Convert.ToInt32(field("shadow_type").FieldType.Resolve().Fields.Single(f => f.Name == "CHARACTER").Constant);
        if (character != 1) throw new InvalidOperationException("ShadowMaker.ShadowType.CHARACTER is " + character + ", PerfCrowdShadow expects 1");
        Count("crowd shadows ShadowMaker hooks", count);
        return count;
    }

    // -mrb-audio-crowd (PerfAudio.cs): AudioManager.PlaySound starts with
    //   if (PerfAudio.SkipPlay(this, type, (int)category, (int)forced_category, (int)char_name, ignore_pause)) return null;
    static int HookAudioCrowd(ModuleDefinition module)
    {
        TypeDefinition audio = GameType(module, "AudioManager");
        if (audio == null) return 0;
        MethodDefinition play = audio.Methods.Single(m => m.Name == "PlaySound" && m.HasBody && m.Parameters.Count == 5);
        FieldDefinition cat = audio.Fields.Single(f => f.Name == "category");
        Instruction first = play.Body.Instructions[0];
        Prepend(play,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, cat),
                Instruction.Create(OpCodes.Ldarg_2),
                Instruction.Create(OpCodes.Ldarg_3),
                Instruction.Create(OpCodes.Ldarg_S, play.Parameters[4]),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfAudio", "SkipPlay")),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldnull),
                Instruction.Create(OpCodes.Ret));
        Count("crowd AudioManager.PlaySound throttle", 1);
        return 1;
    }

    // -mrb-crowd-profile (PerfCrowdProfile.cs): Begin(id)/End(id) around the engine and class-library calls of the
    // crowd's code, and around every physics callback of every behaviour. Id 0 is the timer's own calibration.
    static readonly string[] ProfiledTypes =
    {
        "Character", "Enemy", "Player", "AI", "Weapon", "ShadowMaker", "Corpse", "AudioManager", "FallDetectionZone", "BloodEmitter",
        "PlayerHint", "Toolbox", "Reflection", "ParticleCheck",
    };
    static readonly string[] PhysicsCallbacks = { "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D", "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D" };
    static readonly string[] UnprofiledCallees =
    {
        "UnityEngine.Mathf", "System.Math", "MrbCompat.PerfCrowdProfile", "MrbCompat.DiagPhases", "MrbCompat.PerfPhysicsCrowd::Begin", "MrbCompat.PerfPhysicsCrowd::End",
    };

    static int ProfileCrowdCalls(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        if (module.GetType("MrbCrowdProfNames") != null) throw new InvalidOperationException("MrbCrowdProfNames is already there");
        // About 8000 call sites: only in a measurement build (MRB_CROWD_PROFILE=1 in the rewriter's environment), so
        // the builds that ship don't carry the code.
        if (Environment.GetEnvironmentVariable("MRB_CROWD_PROFILE") != "1")
        {
            Count("crowd profile: not added (MRB_CROWD_PROFILE unset)", 1);
            report.Add("crowd profile: not added (set MRB_CROWD_PROFILE=1 for a measurement build)");
            return 1;
        }
        FieldReference gate = CrowdGate(module, "Profile");
        MethodReference begin = CompatMethod(module, "PerfCrowdProfile", "Begin"), end = CompatMethod(module, "PerfCrowdProfile", "End");
        var ids = new Dictionary<string, int> { { "calibration", 0 } };
        Func<string, int> idOf = key =>
        {
            int id;
            if (!ids.TryGetValue(key, out id)) ids[key] = id = ids.Count;
            return id;
        };
        var subclasses = new HashSet<string>(ProfiledTypes);
        TypeDefinition character = module.GetType("Character");
        int sites = 0;
        foreach (TypeDefinition type in AllTypes(module.Types).ToArray())
        {
            TypeDefinition outer = OuterType(type);
            bool profiled = subclasses.Contains(outer.Name);
            if (!profiled)
                for (TypeDefinition at = outer; at != null && at.BaseType != null && at.BaseType.Scope == module; at = at.BaseType.Resolve())
                    if (at.BaseType.Resolve() == character) { profiled = true; break; }
            if (!profiled) continue;
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody).ToArray())
                foreach (Instruction call in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray())
                {
                    var called = (MethodReference)call.Operand;
                    TypeReference declaring = called.DeclaringType;
                    if (declaring.Scope == module || declaring.Scope == module.Assembly.Name) continue;
                    string full = declaring.FullName;
                    if (UnprofiledCallees.Any(u => full == u || (full + "::" + called.Name) == u)) continue;
                    TypeDefinition resolved;
                    try { resolved = declaring.Resolve(); }
                    catch (AssemblyResolutionException) { continue; }
                    if (resolved == null || resolved.IsValueType || resolved.IsEnum) continue;
                    if (call.Previous != null && call.Previous.OpCode.OpCodeType == OpCodeType.Prefix) continue;
                    string calleeType = declaring is GenericInstanceType ? ((GenericInstanceType)declaring).ElementType.Name.Split('`')[0] : declaring.Name;
                    int id = idOf(outer.Name + ">" + calleeType + "." + called.Name);
                    TimeCall(method, call, id, gate, begin, end);
                    sites++;
                }
        }
        int callbacks = 0;
        foreach (TypeDefinition type in AllTypes(module.Types).Where(IsBehaviour).ToArray())
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody && !m.IsStatic && PhysicsCallbacks.Contains(m.Name) && m.ReturnType.MetadataType == MetadataType.Void).ToArray())
            {
                int id = idOf(type.Name + "." + method.Name);
                Instruction first = method.Body.Instructions[0];
                Prepend(method, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, first),
                        Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, begin));
                foreach (Instruction r in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
                    InsertBeforeRetarget(method, r, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, r),
                                         Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, end));
                callbacks++;
            }

        var holder = new TypeDefinition("", "MrbCrowdProfNames", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                         module.TypeSystem.Object);
        var names = new MethodDefinition("Names", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        ILProcessor il = names.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, string.Join("\n", ids.Select(e => e.Value + " " + e.Key).ToArray()));
        il.Emit(OpCodes.Ret);
        holder.Methods.Add(names);
        module.Types.Add(holder);
        Count("crowd profile call sites", sites);
        Count("crowd profile physics callbacks", callbacks);
        report.Add("crowd profile: " + sites + " call sites and " + callbacks + " physics callbacks, " + ids.Count + " ids");
        return sites + callbacks;
    }
}
