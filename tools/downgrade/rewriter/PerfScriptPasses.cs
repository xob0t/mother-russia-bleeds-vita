using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;

// The script-cost passes (MrbCompat PerfScript*, tools/compat/PerfScript*.cs; docs/script.md). Each hook's rule
// checks its own switch: off the PS Vita, or with the switch at "game", the game runs as shipped.
partial class DowngradeAssemblies
{
    // GameManager.Awake and Toolbox.Awake start with PerfScript.Install(): the PC player runs no
    // RuntimeInitializeOnLoadMethod of MrbCompat (the PS Vita gets it both ways; Install runs once).
    static int HookPerfScriptInstall(ModuleDefinition module)
    {
        MethodReference install = CompatMethod(module, "PerfScript", "Install");
        int count = 0;
        foreach (string name in new[] { "GameManager", "Toolbox" })
        {
            TypeDefinition type = GameType(module, name);
            if (type == null) continue;
            Prepend(MenuMethod(type, "Awake"), Instruction.Create(OpCodes.Call, install));
            count++;
        }
        Count("script install", count);
        return count;
    }

    // PerfScriptDecor (off-screen decor; each test is false off the PS Vita or with -mrb-script-offscreen game):
    // - RotatingSpot.Update: after its clock and GetMovement, before the aim,
    //     if (PerfScriptDecor.SkipSpot(this)) return;
    // - AnimatedSprite.Update: before the frame's sprite (int frame = Floor(current_time / ...)),
    //     if (!move && PerfScriptDecor.SkipSprite(sprite_renderer)) return;
    // - WiggleObject.Update: at its start,
    //     if (PerfScriptDecor.SkipWiggle(this, follow_object)) return;
    static int HookOffscreenDecor(ModuleDefinition module)
    {
        int count = 0;
        TypeDefinition spot = GameType(module, "RotatingSpot");
        if (spot != null)
        {
            MethodDefinition update = MenuMethod(spot, "Update");
            Instruction[] calls = update.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && Calls(i, "RotatingSpot", "GetMovement")).ToArray();
            if (calls.Length != 1) throw new InvalidOperationException("RotatingSpot.Update: " + calls.Length + " GetMovement calls, expected 1");
            Instruction ret = update.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            InsertBeforeRetarget(update, calls[0].Next,
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfScriptDecor", "SkipSpot")),
                                 Instruction.Create(OpCodes.Brtrue, ret));
            Count("script RotatingSpot.Update", 1);
            count++;
        }
        TypeDefinition sprite = GameType(module, "AnimatedSprite");
        if (sprite != null)
        {
            MethodDefinition update = MenuMethod(sprite, "Update");
            Collection<Instruction> body = update.Body.Instructions;
            Instruction[] floors = body.Where(i => i.OpCode == OpCodes.Call && Calls(i, "UnityEngine.Mathf", "Floor")).ToArray();
            if (floors.Length != 1) throw new InvalidOperationException("AnimatedSprite.Update: " + floors.Length + " Mathf.Floor calls, expected 1");
            FieldDefinition currentTime = sprite.Fields.Single(f => f.Name == "current_time");
            // The statement's start: the last "ldarg.0; ldfld current_time" before the Floor.
            Instruction start = null;
            for (Instruction i = floors[0]; i != null; i = i.Previous)
                if (i.OpCode == OpCodes.Ldarg_0 && i.Next.OpCode == OpCodes.Ldfld && i.Next.Operand == currentTime) { start = i; break; }
            if (start == null || body.IndexOf(floors[0]) - body.IndexOf(start) > 12)
                throw new InvalidOperationException("AnimatedSprite.Update: the sprite frame's statement isn't where expected");
            Instruction ret = body.Last(i => i.OpCode == OpCodes.Ret);
            InsertBeforeRetarget(update, start,
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "move")),
                                 Instruction.Create(OpCodes.Brtrue, start),
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "sprite_renderer")),
                                 Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfScriptDecor", "SkipSprite")),
                                 Instruction.Create(OpCodes.Brtrue, ret));
            // Same-frame fast-path at the start of AnimatedSprite.Update for simple looping decor sprites:
            // skips sprite_renderer.color, SkipSprite and r.sprite native calls when frame index is unchanged.
            TypeDefinition manager = GameType(module, "GameManager");
            if (manager != null)
            {
                FieldDefinition lastFrame = AddCounter(module, sprite, "mrb_frame", module.TypeSystem.Int32);
                FieldDefinition delta = manager.Fields.Single(f => f.Name == "delta" && f.IsStatic);
                FieldDefinition spritesField = sprite.Fields.Single(f => f.Name == "sprites");
                MethodReference getCount = module.ImportReference(spritesField.FieldType.Resolve().Methods.Single(m => m.Name == "get_Count"));
                var spritesGeneric = spritesField.FieldType as GenericInstanceType;
                if (spritesGeneric != null)
                {
                    var genCount = new MethodReference("get_Count", module.TypeSystem.Int32, spritesGeneric) { HasThis = true };
                    getCount = module.ImportReference(genCount);
                }
                Instruction origFirst = update.Body.Instructions[0];
                // Reset mrb_frame = -1 in AnimatedSprite.Start / Reset / Launch so first frame always writes.
                foreach (string rname in new[] { "Start", "Reset", "Launch" })
                    foreach (MethodDefinition rm in sprite.Methods.Where(m => m.Name == rname && m.HasBody))
                        Prepend(rm, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldc_I4_M1), Instruction.Create(OpCodes.Stfld, lastFrame));
                // Also reset mrb_frame = -1 when off-screen SkipSprite skips writing the new frame.
                Instruction skipReset = Instruction.Create(OpCodes.Ldarg_0);
                Instruction skipCall = body.Single(i => i.OpCode == OpCodes.Call && Calls(i, "MrbCompat.PerfScriptDecor", "SkipSprite"));
                Instruction skipBranch = skipCall.Next;  // Brtrue ret
                skipBranch.OpCode = OpCodes.Brfalse;
                skipBranch.Operand = start;
                InsertAfter(update.Body.GetILProcessor(), skipBranch,
                            skipReset, Instruction.Create(OpCodes.Ldc_I4_M1), Instruction.Create(OpCodes.Stfld, lastFrame),
                            Instruction.Create(OpCodes.Br, ret));
                Prepend(update,
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "started")), Instruction.Create(OpCodes.Brfalse, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, spritesField), Instruction.Create(OpCodes.Brfalse, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "do_fade")), Instruction.Create(OpCodes.Brtrue, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "always_order")), Instruction.Create(OpCodes.Brtrue, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "move")), Instruction.Create(OpCodes.Brtrue, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "play_once")), Instruction.Create(OpCodes.Brtrue, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "follow_music_pitch")), Instruction.Create(OpCodes.Brtrue, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "shadow_maker")), Instruction.Create(OpCodes.Brtrue, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "current_pause")), Instruction.Create(OpCodes.Ldc_R4, 0f), Instruction.Create(OpCodes.Bgt_Un, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "pause_time")), Instruction.Create(OpCodes.Ldc_R4, 0f), Instruction.Create(OpCodes.Bgt_Un, origFirst),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, currentTime),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "dir")),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, sprite.Fields.Single(f => f.Name == "animation_time")),
                        Instruction.Create(OpCodes.Ldsfld, delta),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, spritesField), Instruction.Create(OpCodes.Callvirt, getCount),
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldflda, lastFrame),
                        Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfScriptDecor", "SameSpriteFrame")),
                        Instruction.Create(OpCodes.Brtrue, ret));
            }
            Count("script AnimatedSprite.Update", 1);
            count++;
        }
        TypeDefinition wiggle = GameType(module, "WiggleObject");
        if (wiggle != null)
        {
            ReturnAtStartIf(MenuMethod(wiggle, "Update"), OpCodes.Brtrue,
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldfld, wiggle.Fields.Single(f => f.Name == "follow_object")),
                            Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfScriptDecor", "SkipWiggle")));
            Count("script WiggleObject.Update", 1);
            count++;
        }
        TypeDefinition blink = GameType(module, "BlinkingLight");
        if (blink != null)
        {
            MethodDefinition update = MenuMethod(blink, "Update");
            Collection<Instruction> body = update.Body.Instructions;
            Instruction[] gets = body.Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && Calls(i, "UnityEngine.Component", "GetComponent")).ToArray();
            if (gets.Length != 2) throw new InvalidOperationException("BlinkingLight.Update: " + gets.Length + " GetComponent calls, expected 2");
            Instruction start = gets[0].Previous;
            if (start == null || start.OpCode != OpCodes.Ldarg_0) throw new InvalidOperationException("BlinkingLight.Update: expected ldarg.0 before GetComponent<Light>");
            Instruction setRange = body.Single(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && Calls(i, "UnityEngine.Light", "set_range"));
            InsertBeforeRetarget(update, start,
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Ldfld, blink.Fields.Single(f => f.Name == "current_intensity")),
                                 Instruction.Create(OpCodes.Ldarg_0),
                                 Instruction.Create(OpCodes.Ldfld, blink.Fields.Single(f => f.Name == "current_range")),
                                 Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfScriptDecor", "SetBlinkingLight")));
            ILProcessor il = update.Body.GetILProcessor();
            Instruction cursor = start;
            while (cursor != null)
            {
                Instruction next = cursor.Next;
                il.Remove(cursor);
                if (cursor == setRange) break;
                cursor = next;
            }
            Count("script BlinkingLight.Update", 1);
            count++;
        }
        return count;
    }
}
