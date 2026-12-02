using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The GPU cost switches' pass (MrbCompat PerfGpu*, tools/compat/PerfGpu*.cs; docs/gpu.md).
partial class DowngradeAssemblies
{
    // GameManager.Awake and Toolbox.Awake start with PerfGpu.Install(): the PC player runs no
    // RuntimeInitializeOnLoadMethod of MrbCompat, so the PC copy gets the switches this way (the PS Vita gets them
    // both ways; Install runs once). Off the PS Vita, Install does nothing without a -mrb-gpu flag.
    static int HookPerfGpuInstall(ModuleDefinition module)
    {
        MethodReference install = CompatMethod(module, "PerfGpu", "Install");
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

    // PerfGpuHeal (-mrb-gpu-heal shafts|lite|off): CameraZoom.Pulse(Player player, bool hard), the zoom pulse of an
    // injection or a sampling, starts with
    //   if (PerfGpuHeal.DropShafts()) player = null;
    // so the player's pulse is the game's own pulse without a player (explosions, mortars): no SunshaftEffect, and so
    // no depth texture left on after it. Zoom, fisheye, blur and lofi palette are the same.
    static int HookHealPulse(ModuleDefinition module)
    {
        TypeDefinition zoom = GameType(module, "CameraZoom");
        if (zoom == null) return 0;
        // Pulse(Player player, bool hard): no such method is a NO MATCH (Count 0), not an exception.
        MethodDefinition[] found = zoom.Methods.Where(m => m.Name == "Pulse" && m.HasBody && m.Parameters.Count == 2 &&
                                                           m.Parameters[0].ParameterType.Name == "Player").ToArray();
        if (found.Length != 1)
        {
            Count("gpu CameraZoom.Pulse heal hook", 0);
            return 0;
        }
        MethodDefinition pulse = found[0];
        Instruction first = pulse.Body.Instructions[0];
        Prepend(pulse,
                Instruction.Create(OpCodes.Call, CompatMethod(module, "PerfGpuHeal", "DropShafts")),
                Instruction.Create(OpCodes.Brfalse, first),
                Instruction.Create(OpCodes.Ldnull),
                Instruction.Create(OpCodes.Starg, pulse.Parameters[0]));
        Count("gpu CameraZoom.Pulse heal hook", 1);
        int extra = 0;
        // Disable RGBSplit while Amount == 0f (Level 8-5 Phase 4 before Real Nekro takes damage) to avoid a
        // 6 ms/frame no-op Graphics.Blit pass; re-enables immediately when percent > 0.
        FieldDefinition rgbSplitField = zoom.Fields.SingleOrDefault(f => f.Name == "rgb_split");
        MethodReference syncRgb = CompatMethod(module, "PerfGpu", "SyncRgbSplit");
        if (rgbSplitField != null)
        {
            FieldReference rgbAmount = module.ImportReference(rgbSplitField.FieldType.Resolve().Fields.Single(f => f.Name == "Amount"));
            foreach (string mname in new[] { "ActivateRGBSplitEffect", "UpdateRGBSplitEffect" })
            {
                MethodDefinition m = zoom.Methods.SingleOrDefault(x => x.Name == mname && x.HasBody);
                if (m == null) continue;
                Instruction ret = m.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                InsertBeforeRetarget(m, ret,
                                     Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, rgbSplitField),
                                     Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, rgbSplitField), Instruction.Create(OpCodes.Ldfld, rgbAmount),
                                     Instruction.Create(OpCodes.Call, syncRgb));
                extra++;
            }
            Count("gpu CameraZoom RGBSplit zero-skip", extra);
        }
        return 1 + extra;
    }

    // PerfGpuBerserk: the merged and tint passes are passes 1 and 2 of the game's own SubShader of
    // Hidden/Colorful/LensDistortionBlur (tools/shaders/vita_gpu.py). Colorful.LensDistortionBlur.OnRenderImage blits with
    //   Graphics.Blit(source, destination, base.Material)
    // which draws every pass of the shader (pass -1), so the game's own lens blur would draw the appended ones too. Here
    // that call becomes Graphics.Blit(source, destination, base.Material, 0): the game's pass, as before. No such call is a
    // NO MATCH.
    static int PinLensBlurPass(ModuleDefinition module)
    {
        TypeDefinition lens = GameType(module, "Colorful.LensDistortionBlur");
        if (lens == null) return 0;
        MethodDefinition render = lens.Methods.FirstOrDefault(m => m.Name == "OnRenderImage" && m.HasBody);
        if (render == null)
        {
            Count("gpu LensDistortionBlur.OnRenderImage Blit pass 0", 0);
            return 0;
        }
        int count = 0;
        ILProcessor il = render.Body.GetILProcessor();
        foreach (Instruction call in render.Body.Instructions.ToArray())
        {
            MethodReference target = (call.OpCode == OpCodes.Call || call.OpCode == OpCodes.Callvirt) ? call.Operand as MethodReference : null;
            if (target == null || target.Name != "Blit" || target.DeclaringType.FullName != "UnityEngine.Graphics" || target.Parameters.Count != 3 ||
                target.Parameters[2].ParameterType.FullName != "UnityEngine.Material")
                continue;
            MethodDefinition withPass = target.DeclaringType.Resolve().Methods.FirstOrDefault(m => m.Name == "Blit" && m.Parameters.Count == 4 &&
                m.Parameters[0].ParameterType.FullName == target.Parameters[0].ParameterType.FullName &&
                m.Parameters[1].ParameterType.FullName == target.Parameters[1].ParameterType.FullName &&
                m.Parameters[2].ParameterType.FullName == "UnityEngine.Material" && m.Parameters[3].ParameterType.FullName == "System.Int32");
            if (withPass == null) throw new InvalidOperationException("UnityEngine.Graphics has no Blit(Texture, RenderTexture, Material, int)");
            il.InsertBefore(call, Instruction.Create(OpCodes.Ldc_I4_0));
            call.Operand = module.ImportReference(withPass);
            count++;
        }
        Count("gpu LensDistortionBlur.OnRenderImage Blit pass 0", count);
        return count;
    }
}
