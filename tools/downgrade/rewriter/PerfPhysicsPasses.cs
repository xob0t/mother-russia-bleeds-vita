using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The crowd's passes (MrbCompat PerfPhysicsStep and PerfPhysicsCrowd, tools/compat/PerfPhysics*.cs;
// docs/physics.md). Off the PS Vita, or with the flags at "game", the game runs as shipped: the hooks are one
// static bool read each. Every field added to a game MonoBehaviour is NotSerialized, so the scenes' serialized
// layout stays the game's.
partial class DowngradeAssemblies
{
    // GameManager.Awake and Toolbox.Awake start with PerfPhysicsStep.Install(): the PC player runs no
    // RuntimeInitializeOnLoadMethod of MrbCompat, so the PC copy gets the flags this way (Install runs once).
    static int HookPerfPhysicsInstall(ModuleDefinition module)
    {
        MethodReference install = CompatMethod(module, "PerfPhysicsStep", "Install");
        int count = 0;
        foreach (string name in new[] { "GameManager", "Toolbox" })
        {
            TypeDefinition type = GameType(module, name);
            if (type == null) continue;
            Prepend(MenuMethod(type, "Awake"), Instruction.Create(OpCodes.Call, install));
            count++;
        }
        Count("physics install", count);
        return count;
    }

    static FieldReference Gate(ModuleDefinition module, string name)
    {
        TypeDefinition gateType;
        if (!compat.TryGetValue("MrbCompat.PerfPhysicsGate", out gateType)) throw new InvalidOperationException("MrbCompat has no PerfPhysicsGate");
        if (gateType.Methods.Any(m => m.IsConstructor && m.IsStatic)) throw new InvalidOperationException("PerfPhysicsGate has a static constructor");
        return module.ImportReference(gateType.Fields.Single(f => f.Name == name));
    }

    static FieldDefinition AddCounter(ModuleDefinition module, TypeDefinition type, string name, TypeReference fieldType)
    {
        if (type.Fields.Any(f => f.Name == name)) throw new InvalidOperationException(type.Name + "." + name + " is already there");
        var added = new FieldDefinition(name, FieldAttributes.Public | FieldAttributes.NotSerialized, fieldType);
        type.Fields.Add(added);
        return added;
    }

    // Character.FixedUpdate: the FindChild cache, the idle characters' throttle and the section profile
    // (PerfPhysicsCrowd.cs says what each does).
    static int HookCharacterFixedUpdate(ModuleDefinition module)
    {
        TypeDefinition character = GameType(module, "Character");
        if (character == null) return 0;
        MethodDefinition fixedUpdate = MenuMethod(character, "FixedUpdate");
        FieldReference idleGate = Gate(module, "Idle"), profileGate = Gate(module, "Profile");
        MethodReference begin = CompatMethod(module, "PerfPhysicsCrowd", "Begin"), end = CompatMethod(module, "PerfPhysicsCrowd", "End");

        // 1. transform.FindChild(name) -> PerfPhysicsCrowd.FindChild(transform, name).
        MethodReference findChild = CompatMethod(module, "PerfPhysicsCrowd", "FindChild");
        int finds = 0;
        foreach (Instruction instruction in fixedUpdate.Body.Instructions)
            if ((instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) && Calls(instruction, "UnityEngine.Transform", "FindChild") &&
                HasParameters((MethodReference)instruction.Operand, "System.String"))
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = findChild;
                finds++;
            }
        Count("physics Character.FixedUpdate FindChild calls", finds);

        // 2. The profile: Begin(id)/End(id) around the calls of the body, by what they call.
        var sections = new Dictionary<string, int>
        {
            { "Character::UpdateBoxes", 2 }, { "Character::CheckFreeze", 3 }, { "Character::CheckBottom", 4 }, { "Character::CheckWalls", 5 },
            { "UnityEngine.Physics2D::LinecastNonAlloc", 6 }, { "MrbCompat.PerfPhysicsCrowd::FindChild", 7 },
            { "UnityEngine.Camera::WorldToViewportPoint", 8 }, { "UnityEngine.Camera::ViewportToWorldPoint", 8 },
        };
        int timed = 0;
        foreach (Instruction call in fixedUpdate.Body.Instructions.Where(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray())
        {
            var called = (MethodReference)call.Operand;
            int id;
            if (!sections.TryGetValue(called.DeclaringType.FullName + "::" + called.Name, out id)) continue;
            TimeCall(fixedUpdate, call, id, profileGate, begin, end);
            timed++;
        }
        Count("physics Character.FixedUpdate profiled calls", timed);

        // 3. The idle test and the throttle at the start.
        FieldDefinition idle = AddCounter(module, character, "mrb_idle", module.TypeSystem.Int32);
        FieldDefinition rest = AddCounter(module, character, "mrb_rest", module.TypeSystem.Int32);
        MethodDefinition quiet = AddQuietTest(module, character);
        Instruction first = fixedUpdate.Body.Instructions[0];
        Instruction ret = fixedUpdate.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        Instruction testQuiet = Instruction.Create(OpCodes.Call, quiet);
        Prepend(fixedUpdate,
                Instruction.Create(OpCodes.Ldsfld, idleGate), Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), testQuiet,
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, character.Methods.Single(m => m.Name == "MrbStepPos")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, idle),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, rest),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, character.Fields.Single(f => f.Name == "ground_box_rigidbody2D")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, character.Fields.Single(f => f.Name == "body_rigidbody2D")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, character.Fields.Single(f => f.Name == "first_pos")),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfPhysicsCrowd", "SkipStep")),
                Instruction.Create(OpCodes.Brtrue, ret));
        TimeCall(fixedUpdate, testQuiet, 1, profileGate, begin, end);

        // 4. The whole method (section 0), outermost.
        first = fixedUpdate.Body.Instructions[0];
        Prepend(fixedUpdate, Instruction.Create(OpCodes.Ldsfld, profileGate), Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Call, begin));
        foreach (Instruction r in fixedUpdate.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
            InsertBeforeRetarget(fixedUpdate, r, Instruction.Create(OpCodes.Ldsfld, profileGate), Instruction.Create(OpCodes.Brfalse, r),
                                 Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Call, end));
        Count("physics Character.FixedUpdate idle hook", 1);
        return finds + timed + 1;
    }

    // Character.LateUpdate starts with
    //   if (PerfPhysicsGate.Late && PerfPhysicsCrowd.SkipLate(MrbLateQuiet(), ref mrb_late, ref mrb_anim, ref mrb_anim_dt, anim, controls_activated))
    //   { shadow_maker.MrbSprite(sprite_renderer.sprite); return; }
    // (the idle characters' LateUpdate one frame in n, their Animators stepped one frame in n).
    static int HookCharacterLateUpdate(ModuleDefinition module)
    {
        TypeDefinition character = GameType(module, "Character"), shadowMaker = GameType(module, "ShadowMaker");
        if (character == null || shadowMaker == null) return 0;
        MethodDefinition lateUpdate = MenuMethod(character, "LateUpdate");
        FieldDefinition late = AddCounter(module, character, "mrb_late", module.TypeSystem.Int32);
        FieldDefinition animState = AddCounter(module, character, "mrb_anim", module.TypeSystem.Int32);
        FieldDefinition animTime = AddCounter(module, character, "mrb_anim_dt", module.TypeSystem.Single);
        MethodDefinition test = AddLateQuietTest(module, character);
        MethodDefinition crowdLate = AddCrowdLateTest(module, character);
        MethodDefinition sync = AddShadowSprite(module, shadowMaker);
        Func<string, FieldDefinition> field = name => character.Fields.Single(f => f.Name == name);
        MethodReference getSprite = Getter(module, field("sprite_renderer").FieldType.Resolve(), "get_sprite");
        FieldReference profileGate = Gate(module, "Profile");
        MethodReference begin = CompatMethod(module, "PerfPhysicsCrowd", "Begin"), end = CompatMethod(module, "PerfPhysicsCrowd", "End");
        Instruction first = lateUpdate.Body.Instructions[0];
        Instruction ret = lateUpdate.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        Instruction callTest = Instruction.Create(OpCodes.Call, test);
        Instruction pushFalse = Instruction.Create(OpCodes.Ldc_I4_0);
        Instruction loadVis = Instruction.Create(OpCodes.Ldarg_0);
        Instruction callGate = Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfPhysicsCrowd", "SkipLate"));
        FieldDefinition visibleField = field("is_visible");
        Prepend(lateUpdate,
                Instruction.Create(OpCodes.Ldsfld, Gate(module, "Late")), Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), callTest,
                Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Brtrue, pushFalse),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, crowdLate),
                Instruction.Create(OpCodes.Br, loadVis),
                pushFalse,
                loadVis, Instruction.Create(OpCodes.Ldfld, visibleField),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, late),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, animState),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, animTime),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("anim")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("controls_activated")),
                callGate,
                Instruction.Create(OpCodes.Brfalse, first),
                // Skipped: if visible, the shadow takes the Body's current sprite; if off-screen, return immediately.
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, visibleField),
                Instruction.Create(OpCodes.Brfalse, ret),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("shadow_maker")),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field("sprite_renderer")),
                Instruction.Create(OpCodes.Callvirt, getSprite),
                Instruction.Create(OpCodes.Callvirt, sync),
                Instruction.Create(OpCodes.Br, ret));
        TimeCall(lateUpdate, callTest, 9, profileGate, begin, end);
        TimeCall(lateUpdate, callGate, 10, profileGate, begin, end);
        Count("physics Character.LateUpdate idle hook", 1);
        return 1;
    }

    // void ShadowMaker.MrbSprite(Sprite sprite): what ShadowMaker.Animate does to the sprites (its renderer's and
    // the reflection's), without the position, flip and rotation, which don't change while the character stands.
    static MethodDefinition AddShadowSprite(ModuleDefinition module, TypeDefinition shadowMaker)
    {
        FieldDefinition renderer = shadowMaker.Fields.Single(f => f.Name == "sprite_renderer");
        FieldDefinition reflection = shadowMaker.Fields.Single(f => f.Name == "reflection_renderer");
        MethodDefinition getter = renderer.FieldType.Resolve().Methods.Single(m => m.Name == "get_sprite" && m.Parameters.Count == 0);
        MethodReference setSprite = module.ImportReference(renderer.FieldType.Resolve().Methods.Single(m => m.Name == "set_sprite" && m.Parameters.Count == 1));
        var method = new MethodDefinition("MrbSprite", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
        method.Parameters.Add(new ParameterDefinition("sprite", ParameterAttributes.None, module.ImportReference(getter.ReturnType)));
        shadowMaker.Methods.Add(method);
        ILProcessor il = method.Body.GetILProcessor();
        Instruction noRenderer = Instruction.Create(OpCodes.Nop), done = Instruction.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, renderer); il.Emit(OpCodes.Brfalse, noRenderer);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, renderer); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, setSprite);
        il.Append(noRenderer);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, reflection); il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, reflection); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, setSprite);
        il.Append(done);
        return method;
    }

    // Enemy.Update starts with
    //   if (PerfPhysicsGate.Update && PerfPhysicsCrowd.SkipUpdate(MrbCampIdle(), ref mrb_upd, ref mrb_upd_dt, ref GameManager.delta)) return;
    // and every return goes through PerfPhysicsCrowd.UpdateDone(ref GameManager.delta): an idle CAMP spectator runs
    // its Update one frame in n, with the skipped frames' time added to GameManager.delta for that one call (every
    // timer and AI cooldown in Character.Update, Enemy.Update and UpdateAI counts GameManager.delta), and the
    // frame's own delta put back after it.
    static int HookEnemyUpdate(ModuleDefinition module)
    {
        TypeDefinition enemy = GameType(module, "Enemy"), manager = GameType(module, "GameManager");
        if (enemy == null || manager == null) return 0;
        MethodDefinition update = MenuMethod(enemy, "Update");
        FieldDefinition count = AddCounter(module, enemy, "mrb_upd", module.TypeSystem.Int32);
        FieldDefinition debt = AddCounter(module, enemy, "mrb_upd_dt", module.TypeSystem.Single);
        FieldDefinition delta = manager.Fields.Single(f => f.Name == "delta" && f.IsStatic);
        MethodDefinition test = AddCampIdleTest(module, enemy, manager);
        MethodDefinition crowdTest = AddCrowdWalkTest(module, enemy, manager);
        MethodReference done = CompatMethod(module, "PerfPhysicsCrowd", "UpdateDone");
        Instruction first = update.Body.Instructions[0];
        Instruction ret = update.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        Instruction callTest = Instruction.Create(OpCodes.Call, test);
        Instruction pushFalse = Instruction.Create(OpCodes.Ldc_I4_0);
        Instruction loadVis = Instruction.Create(OpCodes.Ldarg_0);
        FieldDefinition visibleField = enemy.BaseType.Resolve().Fields.Single(f => f.Name == "is_visible");
        Prepend(update,
                Instruction.Create(OpCodes.Ldsfld, Gate(module, "Update")), Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldarg_0), callTest,
                Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Brtrue, pushFalse),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, crowdTest),
                Instruction.Create(OpCodes.Br, loadVis),
                pushFalse,
                loadVis, Instruction.Create(OpCodes.Ldfld, visibleField),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, count),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, debt),
                Instruction.Create(OpCodes.Ldsflda, delta),
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfPhysicsCrowd", "SkipUpdate")),
                Instruction.Create(OpCodes.Brtrue, ret));
        TimeCall(update, callTest, 11, Gate(module, "Profile"), CompatMethod(module, "PerfPhysicsCrowd", "Begin"), CompatMethod(module, "PerfPhysicsCrowd", "End"));
        int rets = BeforeRets(update, () => new[] { Instruction.Create(OpCodes.Ldsflda, delta), Instruction.Create(OpCodes.Call, done) });
        Count("physics Enemy.Update idle hook", 1);
        Count("physics Enemy.Update returns", rets);
        return 1 + rets;
    }

    // The game's code that uses the frame's delta (GameManager.delta) once per fixed step, so that what it adds up to
    // in a second depends on how many steps run: Character.UpdateBoxes (the hit shake's timer body_vibration_time,
    // and the lerps of a ground punch's pull, a grab's pull and a pending ground move), Character.CheckFreeze (the
    // Body's lerp back over its ground box in a horizontal freeze) and Corpse.FixedUpdate (a corpse's slide
    // friction). Each read of GameManager.delta there goes through PerfPhysicsStep.StepDelta, which scales it by the
    // fixed step over 0.02 s (1 at the game's 50 Hz: the same value).
    static int ScaleStepDelta(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        TypeDefinition manager = GameType(module, "GameManager"), character = GameType(module, "Character"), corpse = GameType(module, "Corpse");
        if (manager == null || character == null || corpse == null) return 0;
        FieldDefinition delta = manager.Fields.Single(f => f.Name == "delta" && f.IsStatic);
        MethodReference scale = CompatMethod(module, "PerfPhysicsStep", "StepDelta");
        int count = 0;
        foreach (MethodDefinition method in new[] { character.Methods.Single(m => m.Name == "UpdateBoxes" && m.HasBody), character.Methods.Single(m => m.Name == "CheckFreeze" && m.HasBody),
                                                    MenuMethod(corpse, "FixedUpdate") })
        {
            ILProcessor il = method.Body.GetILProcessor();
            foreach (Instruction load in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).Resolve() == delta).ToArray())
            {
                il.InsertAfter(load, Instruction.Create(OpCodes.Call, scale));
                count++;
            }
        }
        if (count != 6) throw new InvalidOperationException("expected 6 per-step reads of GameManager.delta, found " + count);
        Count("physics per-step GameManager.delta reads scaled", count);
        return count;
    }

    // if (PerfPhysicsGate.Profile) Begin(id); <call>; if (PerfPhysicsGate.Profile) End(id); with the call's
    // arguments (and then its result) on the stack across the tests, which leave it alone.
    static void TimeCall(MethodDefinition method, Instruction call, int id, FieldReference gate, MethodReference begin, MethodReference end)
    {
        Instruction after = call.Next;
        InsertBeforeRetarget(method, call, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, call),
                             Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, begin));
        InsertAfter(method.Body.GetILProcessor(), call, Instruction.Create(OpCodes.Ldsfld, gate), Instruction.Create(OpCodes.Brfalse, after),
                    Instruction.Create(OpCodes.Ldc_I4, id), Instruction.Create(OpCodes.Call, end));
    }

    // Builds a bool test method out of field tests. Each test that fails branches to a stub of its own:
    // PerfPhysicsCrowd.NotQuiet("<prefix><test>") (counted with -mrb-fixed-profile) and false. Anything unexpected
    // (NaN, a missing object) fails, so the game's code runs.
    class QuietTest
    {
        readonly ModuleDefinition module;
        readonly TypeDefinition type;
        readonly string prefix;
        readonly List<Tuple<Instruction, string>> stubs = new List<Tuple<Instruction, string>>();
        readonly Dictionary<string, VariableDefinition> locals = new Dictionary<string, VariableDefinition>();
        public readonly MethodDefinition Method;
        public readonly ILProcessor Il;

        public QuietTest(ModuleDefinition module, TypeDefinition type, string name, string prefix)
        {
            this.module = module;
            this.type = type;
            this.prefix = prefix;
            Method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
            type.Methods.Add(Method);
            Method.Body.InitLocals = true;
            Il = Method.Body.GetILProcessor();
        }

        public Instruction Fail(string reason)
        {
            var stub = Tuple.Create(Instruction.Create(OpCodes.Ldstr, prefix + reason), reason);
            stubs.Add(stub);
            return stub.Item1;
        }

        // A field of the type or of a type it derives from.
        public FieldDefinition Field(string name)
        {
            for (TypeDefinition at = type; at != null; at = at.BaseType == null || at.BaseType.Scope != module ? null : at.BaseType.Resolve())
            {
                FieldDefinition found = at.Fields.SingleOrDefault(f => f.Name == name);
                if (found != null) return found;
            }
            throw new InvalidOperationException(type.Name + " has no field " + name);
        }

        public void Load(string name) { Il.Emit(OpCodes.Ldarg_0); Il.Emit(OpCodes.Ldfld, Field(name)); }
        public void NotNull(string name) { Load(name); Il.Emit(OpCodes.Brfalse, Fail(name + "=null")); }
        public void IsNull(string name) { Load(name); Il.Emit(OpCodes.Brtrue, Fail(name)); }
        public void IsTrue(string name) { Load(name); Il.Emit(OpCodes.Brfalse, Fail("!" + name)); }
        public void IsFalse(string name) { Load(name); Il.Emit(OpCodes.Brtrue, Fail(name)); }
        public void IsZero(string name) { Load(name); Il.Emit(OpCodes.Ldc_R4, 0f); Il.Emit(OpCodes.Bne_Un, Fail(name)); }
        public void NotPositive(string name) { Load(name); Il.Emit(OpCodes.Ldc_R4, 0f); Il.Emit(OpCodes.Bgt_Un, Fail(name)); }
        public void Calls(MethodReference test, string reason) { Il.Emit(OpCodes.Ldarg_0); Il.Emit(OpCodes.Call, test); Il.Emit(OpCodes.Brfalse, Fail(reason)); }

        // A local of a value type, by its type's name.
        public VariableDefinition Local(TypeReference valueType)
        {
            VariableDefinition local;
            if (!locals.TryGetValue(valueType.FullName, out local))
            {
                local = new VariableDefinition(module.ImportReference(valueType));
                Method.Body.Variables.Add(local);
                locals[valueType.FullName] = local;
            }
            return local;
        }

        // The Vector2 on the stack is (0, 0).
        public void Vector2Zero(TypeDefinition vector2, string reason)
        {
            VariableDefinition v = Local(vector2);
            Il.Emit(OpCodes.Stloc, v);
            foreach (string axis in new[] { "x", "y" })
            {
                Il.Emit(OpCodes.Ldloca, v);
                Il.Emit(OpCodes.Ldfld, module.ImportReference(vector2.Fields.Single(f => f.Name == axis)));
                Il.Emit(OpCodes.Ldc_R4, 0f);
                Il.Emit(OpCodes.Bne_Un, Fail(reason + "." + axis));
            }
        }

        public MethodDefinition Finish(MethodReference notQuiet)
        {
            Il.Emit(OpCodes.Ldc_I4_1);
            Il.Emit(OpCodes.Ret);
            foreach (var stub in stubs)
            {
                Il.Append(stub.Item1);
                Il.Emit(OpCodes.Call, notQuiet);
                Il.Emit(OpCodes.Ldc_I4_0);
                Il.Emit(OpCodes.Ret);
            }
            return Method;
        }
    }

    static MethodReference Getter(ModuleDefinition module, TypeDefinition from, string name)
    {
        for (TypeDefinition at = from; at != null; at = at.BaseType == null ? null : at.BaseType.Resolve())
        {
            MethodDefinition found = at.Methods.SingleOrDefault(m => m.Name == name && m.Parameters.Count == 0);
            if (found != null) return module.ImportReference(found);
        }
        throw new InvalidOperationException("no " + name + " on " + from.FullName + " or above");
    }

    // bool Character.MrbQuiet(): true for a character Character.FixedUpdate has nothing to do for but rewrite its
    // transforms with the values they have and run its wall linecasts (PerfPhysicsCrowd.cs).
    static MethodDefinition AddQuietTest(ModuleDefinition module, TypeDefinition character)
    {
        FieldDefinition gx = AddCounter(module, character, "mrb_gx", module.TypeSystem.Single);
        FieldDefinition gy = AddCounter(module, character, "mrb_gy", module.TypeSystem.Single);
        AddStepPosition(module, character, gx, gy);
        var t = new QuietTest(module, character, "MrbQuiet", "");
        ILProcessor il = t.Il;
        TypeDefinition vector2 = t.Field("enemy_ground_pos").FieldType.Resolve();
        TypeDefinition rigidbody = t.Field("body_rigidbody2D").FieldType.Resolve();
        TypeDefinition spring = t.Field("joint").FieldType.Resolve();
        MethodReference velocity = Getter(module, rigidbody, "get_velocity");
        MethodReference distance = Getter(module, spring, "get_distance");
        MethodReference enabled = Getter(module, spring, "get_enabled");
        MethodReference isBoss = character.Methods.Single(m => m.Name == "IsBoss" && m.Parameters.Count == 0);
        FieldReference suction = module.ImportReference(module.GetType("BossMouth").Fields.Single(f => f.Name == "suction_characters_speed" && f.IsStatic));
        FieldReference wind = module.ImportReference(module.GetType("BossNekro").Fields.Single(f => f.Name == "force_field_current_wind_force" && f.IsStatic));

        // Only the game's AI characters, never a player or a boss.
        t.NotNull("enemy_script");
        t.Load("char_name"); il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.Blt, t.Fail("player"));
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, isBoss); il.Emit(OpCodes.Brtrue, t.Fail("boss"));
        // Its objects (the game's own FixedUpdate returns without a ground box).
        foreach (string name in new[] { "ground_box", "body_rigidbody2D", "ground_box_rigidbody2D", "joint" }) t.NotNull(name);
        // Standing on the ground, held to its ground box.
        t.IsTrue("grounded");
        t.Load("joint"); il.Emit(OpCodes.Callvirt, enabled); il.Emit(OpCodes.Brfalse, t.Fail("!joint.enabled"));
        t.Load("joint"); il.Emit(OpCodes.Callvirt, distance); il.Emit(OpCodes.Ldc_R4, 0.02f); il.Emit(OpCodes.Bgt_Un, t.Fail("joint.distance"));
        // Alive, and nothing in progress.
        t.Load("current_life"); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Ble_Un, t.Fail("dead"));
        foreach (string name in new[] { "punched", "struck", "hited", "hard_punched", "ejected", "bounce", "catched", "grab", "sliding", "slashing",
                                        "crushed", "spawn_attack", "jump", "land", "pre_fall", "hited_balls", "freeze_horizontal", "fatality_on" })
            t.IsFalse(name);
        foreach (string name in new[] { "grab_char_script", "catcher_script", "char_fatality" }) t.IsNull(name);
        foreach (string name in new[] { "throwing", "dash" }) t.IsFalse(name);
        foreach (string name in new[] { "slide_speed", "slash_speed", "slash_speed_y", "slide_back", "freeze_cooldown", "attack_freeze_cooldown", "temp_throw_damage" })
            t.IsZero(name);
        t.NotPositive("body_vibration_time");
        // No pending ground move (UpdateBoxes' lerps).
        foreach (string name in new[] { "enemy_ground_pos", "destination_position" }) { t.Load(name); t.Vector2Zero(vector2, name); }
        // Not walking: the AI's Move sets the ground box's velocity (exactly 0 when it stands). The Body's own
        // velocity is not tested: it hangs on the spring joint under gravity and is never exactly 0 at rest, and in
        // FixedUpdate it only decides whether CheckWalls casts, which for a grounded character that isn't punched
        // has no effect but clearing a pending ground move (which a quiet character has not).
        // A ground box with a velocity counts as standing when the last physics step didn't move it (the AI walks it
        // into something: the CAMP spectators walk back toward the spot they started on and some never reach it);
        // MrbStepPos records the position before each step, in Character.FixedUpdate's hook only.
        VariableDefinition v = t.Local(vector2);
        Instruction standing = Instruction.Create(OpCodes.Nop), walking = Instruction.Create(OpCodes.Nop);
        t.Load("ground_box_rigidbody2D"); il.Emit(OpCodes.Callvirt, velocity); il.Emit(OpCodes.Stloc, v);
        il.Emit(OpCodes.Ldloca, v); il.Emit(OpCodes.Ldfld, module.ImportReference(vector2.Fields.Single(f => f.Name == "x"))); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un, walking);
        il.Emit(OpCodes.Ldloca, v); il.Emit(OpCodes.Ldfld, module.ImportReference(vector2.Fields.Single(f => f.Name == "y"))); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un, walking);
        il.Emit(OpCodes.Br, standing);
        il.Append(walking);
        TypeDefinition vector3 = t.Field("start_scale").FieldType.Resolve();
        MethodReference getTransform = Getter(module, t.Field("ground_box").FieldType.Resolve(), "get_transform");
        MethodReference position = Getter(module, getTransform.ReturnType.Resolve(), "get_position");
        VariableDefinition p = t.Local(vector3);
        VariableDefinition d = new VariableDefinition(module.TypeSystem.Single);
        t.Method.Body.Variables.Add(d);
        t.Load("ground_box"); il.Emit(OpCodes.Callvirt, getTransform); il.Emit(OpCodes.Callvirt, position); il.Emit(OpCodes.Stloc, p);
        foreach (string axis in new[] { "x", "y" })
        {
            il.Emit(OpCodes.Ldloca, p); il.Emit(OpCodes.Ldfld, module.ImportReference(vector3.Fields.Single(f => f.Name == axis)));
            t.Load("mrb_g" + axis); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, d);
            il.Emit(OpCodes.Ldloc, d); il.Emit(OpCodes.Ldc_R4, 0.006f); il.Emit(OpCodes.Bgt, t.Fail("walking"));
            il.Emit(OpCodes.Ldloc, d); il.Emit(OpCodes.Ldc_R4, -0.006f); il.Emit(OpCodes.Blt, t.Fail("walking"));
        }
        il.Emit(OpCodes.Call, CompatMethod(module, "PerfPhysicsCrowd", "Blocked"));
        il.Append(standing);
        // No level-wide push (Level 8-5's suction and force field move every character in FixedUpdate).
        il.Emit(OpCodes.Ldsfld, suction); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bgt_Un, t.Fail("suction"));
        il.Emit(OpCodes.Ldsfld, wind); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bgt_Un, t.Fail("force_field"));
        return t.Finish(CompatMethod(module, "PerfPhysicsCrowd", "NotQuiet"));
    }

    // void Character.MrbStepPos(): while the ground box has a velocity, mrb_gx/mrb_gy = its position (called from
    // Character.FixedUpdate's hook, before the step moves it).
    static void AddStepPosition(ModuleDefinition module, TypeDefinition character, FieldDefinition gx, FieldDefinition gy)
    {
        var method = new MethodDefinition("MrbStepPos", MethodAttributes.Public | MethodAttributes.HideBySig, module.TypeSystem.Void);
        character.Methods.Add(method);
        method.Body.InitLocals = true;
        ILProcessor il = method.Body.GetILProcessor();
        FieldDefinition box = character.Fields.Single(f => f.Name == "ground_box"), body = character.Fields.Single(f => f.Name == "ground_box_rigidbody2D");
        TypeDefinition vector2 = character.Fields.Single(f => f.Name == "enemy_ground_pos").FieldType.Resolve();
        TypeDefinition vector3 = character.Fields.Single(f => f.Name == "start_scale").FieldType.Resolve();
        MethodReference velocity = Getter(module, body.FieldType.Resolve(), "get_velocity");
        MethodReference getTransform = Getter(module, box.FieldType.Resolve(), "get_transform");
        MethodReference position = Getter(module, getTransform.ReturnType.Resolve(), "get_position");
        var v = new VariableDefinition(module.ImportReference(vector2));
        var p = new VariableDefinition(module.ImportReference(vector3));
        method.Body.Variables.Add(v);
        method.Body.Variables.Add(p);
        Instruction store = Instruction.Create(OpCodes.Nop), done = Instruction.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, box); il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, body); il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, body); il.Emit(OpCodes.Callvirt, velocity); il.Emit(OpCodes.Stloc, v);
        il.Emit(OpCodes.Ldloca, v); il.Emit(OpCodes.Ldfld, module.ImportReference(vector2.Fields.Single(f => f.Name == "x"))); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un, store);
        il.Emit(OpCodes.Ldloca, v); il.Emit(OpCodes.Ldfld, module.ImportReference(vector2.Fields.Single(f => f.Name == "y"))); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Bne_Un, store);
        il.Emit(OpCodes.Br, done);
        il.Append(store);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, box); il.Emit(OpCodes.Callvirt, getTransform); il.Emit(OpCodes.Callvirt, position); il.Emit(OpCodes.Stloc, p);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloca, p); il.Emit(OpCodes.Ldfld, module.ImportReference(vector3.Fields.Single(f => f.Name == "x"))); il.Emit(OpCodes.Stfld, gx);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloca, p); il.Emit(OpCodes.Ldfld, module.ImportReference(vector3.Fields.Single(f => f.Name == "y"))); il.Emit(OpCodes.Stfld, gy);
        il.Append(done);
    }

    // bool Character.MrbLateQuiet(): MrbQuiet, and nothing LateUpdate shows would change: no Animator parameter
    // source active (punch, combo, focus, block, special, charge, pick, run, berserk, invulnerability), no weapon,
    // no looping particle emitter, no material fade, no pending flip, no breath, its sprite already facing dir_x
    // (localScale.x == dir_x * start_scale.x), and the objects LateUpdate's skipped frames use (Animator, shadow,
    // sprite) there. For such a character LateUpdate sets the same Animator parameters, sorting order and
    // positions every frame; what changes is the Body's sprite as its Animator plays, which the shadow copies.
    static MethodDefinition AddLateQuietTest(ModuleDefinition module, TypeDefinition character)
    {
        var t = new QuietTest(module, character, "MrbLateQuiet", "late:");
        ILProcessor il = t.Il;
        t.Calls(character.Methods.Single(m => m.Name == "MrbQuiet"), "busy");
        foreach (string name in new[] { "anim", "shadow_maker", "sprite_renderer" }) t.NotNull(name);
        foreach (string name in new[] { "punch", "combo", "focus", "blocking", "special", "charge", "pick", "run", "berserk", "invulnerability",
                                        "temp_material_smooth", "do_flip" })
            t.IsFalse(name);
        foreach (string name in new[] { "weapon", "particle_emitter_loop", "breath_object" }) t.IsNull(name);
        // transform.localScale.x == dir_x * start_scale.x
        TypeDefinition vector3 = t.Field("start_scale").FieldType.Resolve();
        MethodReference getTransform = Getter(module, character, "get_transform");
        MethodReference localScale = Getter(module, getTransform.ReturnType.Resolve(), "get_localScale");
        FieldReference x = module.ImportReference(vector3.Fields.Single(f => f.Name == "x"));
        VariableDefinition scale = t.Local(vector3);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, getTransform); il.Emit(OpCodes.Callvirt, localScale); il.Emit(OpCodes.Stloc, scale);
        il.Emit(OpCodes.Ldloca, scale); il.Emit(OpCodes.Ldfld, x);
        t.Load("dir_x"); il.Emit(OpCodes.Conv_R4);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldflda, t.Field("start_scale")); il.Emit(OpCodes.Ldfld, x);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Bne_Un, t.Fail("flip"));
        return t.Finish(CompatMethod(module, "PerfPhysicsCrowd", "NotQuiet"));
    }

    // bool Enemy.MrbCampIdle(): MrbLateQuiet, and a spectator: the AI in its CAMP state (it only walks back to where
    // it stood and turns to face its target), not human-driven, not dead, fading, cinematic-only or waiting to
    // spawn, not seeking a weapon or a destination, no explosion counting down, no scene transition.
    static MethodDefinition AddCampIdleTest(ModuleDefinition module, TypeDefinition enemy, TypeDefinition manager)
    {
        var t = new QuietTest(module, enemy, "MrbCampIdle", "update:");
        ILProcessor il = t.Il;
        TypeDefinition character = enemy.BaseType.Resolve();
        t.Calls(character.Methods.Single(m => m.Name == "MrbLateQuiet"), "busy");
        t.NotNull("ai");
        TypeDefinition ai = t.Field("ai").FieldType.Resolve();
        MethodReference getState = module.ImportReference(ai.Methods.Single(m => m.Name == "GetState" && m.Parameters.Count == 0));
        int camp = Convert.ToInt32(getState.ReturnType.Resolve().Fields.Single(f => f.Name == "CAMP").Constant);
        t.Load("ai"); il.Emit(OpCodes.Callvirt, getState); il.Emit(OpCodes.Ldc_I4, camp); il.Emit(OpCodes.Bne_Un, t.Fail("!camp"));
        foreach (string name in new[] { "is_player", "dead", "disappear", "cinematic_only", "spawn_waiting" }) t.IsFalse(name);
        t.IsNull("seek_weapon");
        t.IsZero("explosion_timer");
        TypeDefinition vector2 = t.Field("target_destination").FieldType.Resolve();
        t.Load("target_destination"); t.Vector2Zero(vector2, "target_destination");
        il.Emit(OpCodes.Ldsfld, manager.Fields.Single(f => f.Name == "scene_transition" && f.IsStatic)); il.Emit(OpCodes.Brtrue, t.Fail("scene_transition"));
        return t.Finish(CompatMethod(module, "PerfPhysicsCrowd", "NotQuiet"));
    }

    // bool Character.MrbCrowdLate(): non-boss, living, grounded AI enemy with no gun/grab/ejection/particles.
    // Under heavy crowds (>= 8 enemies), Character.LateUpdate runs at 30 Hz while ShadowMaker.MrbSprite keeps shadows
    // synced to the 60 Hz Animator every frame. Melee weapons are allowed (only Weapon.Type.GUN = 20 is rotated in
    // Character.LateUpdate).
    static MethodDefinition AddCrowdLateTest(ModuleDefinition module, TypeDefinition character)
    {
        var t = new QuietTest(module, character, "MrbCrowdLate", "crowd_late:");
        ILProcessor il = t.Il;
        MethodReference isBoss = character.Methods.Single(m => m.Name == "IsBoss" && m.Parameters.Count == 0);
        t.NotNull("enemy_script");
        t.Load("char_name"); il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.Blt, t.Fail("player"));
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, isBoss); il.Emit(OpCodes.Brtrue, t.Fail("boss"));
        t.IsTrue("grounded");
        t.Load("current_life"); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Ble_Un, t.Fail("dead"));
        foreach (string name in new[] { "shadow_maker", "sprite_renderer" }) t.NotNull(name);
        foreach (string name in new[] { "ejected", "catched", "grab", "crushed", "do_flip", "temp_material_smooth" })
            t.IsFalse(name);
        foreach (string name in new[] { "grab_char_script", "catcher_script", "char_fatality", "particle_emitter_loop", "breath_object" })
            t.IsNull(name);
        // Only exclude guns (Weapon.Type.GUN = 20); melee weapons need no per-frame rotation in Character.LateUpdate.
        FieldDefinition weaponField = t.Field("weapon");
        FieldDefinition weaponType = weaponField.FieldType.Resolve().Fields.Single(f => f.Name == "type");
        Instruction noGun = Instruction.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, weaponField); il.Emit(OpCodes.Brfalse, noGun);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, weaponField); il.Emit(OpCodes.Ldfld, weaponType);
        il.Emit(OpCodes.Ldc_I4, 20); il.Emit(OpCodes.Beq, t.Fail("gun"));
        il.Append(noGun);
        return t.Finish(CompatMethod(module, "PerfPhysicsCrowd", "NotQuiet"));
    }

    // bool Enemy.MrbCrowdWalk(): non-boss, living, grounded AI enemy either:
    //  - fighting another NPC (target_script.char_name >= 4, e.g. prisoner vs guard in Level 2-2), OR
    //  - walking / repositioning (not mid-attack, hit, grab, dash or charge).
    // Under crowd load (>= 6 enemies), Enemy.Update ticks at 30 Hz with accumulated GameManager.delta; any enemy
    // targeting a player returns to full 60 Hz the instant it attacks, jumps, grabs or takes a hit.
    static MethodDefinition AddCrowdWalkTest(ModuleDefinition module, TypeDefinition enemy, TypeDefinition manager)
    {
        var t = new QuietTest(module, enemy, "MrbCrowdWalk", "crowd:");
        ILProcessor il = t.Il;
        TypeDefinition character = enemy.BaseType.Resolve();
        MethodReference isBoss = character.Methods.Single(m => m.Name == "IsBoss" && m.Parameters.Count == 0);
        t.Load("char_name"); il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.Blt, t.Fail("player"));
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, isBoss); il.Emit(OpCodes.Brtrue, t.Fail("boss"));
        t.IsTrue("grounded");
        t.Load("current_life"); il.Emit(OpCodes.Ldc_R4, 0f); il.Emit(OpCodes.Ble_Un, t.Fail("dead"));
        foreach (string name in new[] { "is_player", "dead", "disappear", "cinematic_only", "spawn_waiting",
                                        "ejected", "catched", "grab", "crushed", "jump" })
            t.IsFalse(name);
        foreach (string name in new[] { "grab_char_script", "catcher_script", "char_fatality" }) t.IsNull(name);
        foreach (string name in new[] { "freeze_cooldown", "explosion_timer" }) t.IsZero(name);
        il.Emit(OpCodes.Ldsfld, manager.Fields.Single(f => f.Name == "scene_transition" && f.IsStatic)); il.Emit(OpCodes.Brtrue, t.Fail("scene_transition"));
        // Fast accept: NPC-vs-NPC rioter (target_script != null && target_script.char_name >= 4).
        FieldDefinition targetScript = t.Field("target_script");
        FieldDefinition charName = character.Fields.Single(f => f.Name == "char_name");
        Instruction checkCombat = Instruction.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, targetScript); il.Emit(OpCodes.Brfalse, checkCombat);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, targetScript); il.Emit(OpCodes.Ldfld, charName);
        il.Emit(OpCodes.Ldc_I4_4); il.Emit(OpCodes.Blt, checkCombat);
        il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ret);
        il.Append(checkCombat);
        foreach (string name in new[] { "punched", "struck", "hited", "hard_punched", "sliding", "slashing",
                                        "punch", "combo", "focus", "blocking", "special", "charge", "throwing", "dash" })
            t.IsFalse(name);
        return t.Finish(CompatMethod(module, "PerfPhysicsCrowd", "NotQuiet"));
    }
}
