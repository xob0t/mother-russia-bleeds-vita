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
        return count;
    }
}
