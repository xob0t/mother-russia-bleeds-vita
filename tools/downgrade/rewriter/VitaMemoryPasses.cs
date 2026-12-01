using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The PS Vita's 26 MB of physically contiguous memory kept for video playback: MrbCompat.VitaMemory hands it to the
// heap via UnityEngine.PSVita.PSVitaVideoPlayer.TransferMemToHeap() (in UnityEngine.PSVitaModule in Unity 2018.2).
// Skipped cleanly on Windows builds where UnityEngine.PSVitaModule is absent.
partial class DowngradeAssemblies
{
    static int AddFmvTransfer(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return 0;
        TypeDefinition player;
        if (!target.TryGetValue("UnityEngine.PSVita.PSVitaVideoPlayer", out player)) return 0;
        if (module.GetType("MrbVitaMemory") != null) throw new InvalidOperationException("MrbVitaMemory is already there");
        MethodReference targetMethod = module.ImportReference(player.Methods.Single(m => m.Name == "TransferMemToHeap"));
        var holder = new TypeDefinition("", "MrbVitaMemory", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class,
                                        module.TypeSystem.Object);
        var transfer = new MethodDefinition("TransferMemToHeap", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                                            module.TypeSystem.Boolean);
        ILProcessor il = transfer.Body.GetILProcessor();
        il.Emit(OpCodes.Call, targetMethod);
        il.Emit(OpCodes.Ret);
        holder.Methods.Add(transfer);
        module.Types.Add(holder);
        return 1;
    }
}
