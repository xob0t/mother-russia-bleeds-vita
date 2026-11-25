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
}
