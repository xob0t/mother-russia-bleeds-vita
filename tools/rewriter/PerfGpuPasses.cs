using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The GPU cost switches' pass (MrbCompat PerfGpu*, tools/compat/PerfGpu*.cs; docs/gpu.md).
partial class MrbRewriter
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
        return 1;
    }
}
