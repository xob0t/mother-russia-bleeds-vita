using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The PS Vita's 26 MB of physically contiguous memory that the player keeps for video playback (docs/memory.md).
// The game plays no video on the PS Vita (its two splash movies are skipped: docs/code.md), so MrbCompat
// VitaMemory hands that memory to the heap before the first scene loads, through
// UnityEngine.PSVita.PSVitaVideoPlayer.TransferMemToHeap(). That API exists only in the PS Vita player's
// UnityEngine (MrbCompat is compiled against the editor's), and reached by reflection alone the player build strips
// it, so the game assembly gets a class MrbVitaMemory whose static TransferMemToHeap() calls it directly; the
// linker keeps it (link.xml keeps MRB.Game whole). MrbCompat calls it by reflection on the PS Vita only, so no
// other player ever compiles the method.
partial class MrbRewriter
{
    static int AddFmvTransfer(ModuleDefinition module)
    {
        if (module.GetType("MrbVitaMemory") != null) throw new InvalidOperationException("MrbVitaMemory is already there");
        AssemblyNameReference engine = module.AssemblyReferences.Single(r => r.Name == "UnityEngine");
        var player = new TypeReference("UnityEngine.PSVita", "PSVitaVideoPlayer", module, engine);
        var target = new MethodReference("TransferMemToHeap", module.TypeSystem.Boolean, player) { HasThis = false };
        var holder = new TypeDefinition("", "MrbVitaMemory", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                        module.TypeSystem.Object);
        var transfer = new MethodDefinition("TransferMemToHeap", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                                            module.TypeSystem.Boolean);
        ILProcessor il = transfer.Body.GetILProcessor();
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        holder.Methods.Add(transfer);
        module.Types.Add(holder);
        return 1;
    }
}
