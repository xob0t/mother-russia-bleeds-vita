using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The IL helpers the passes share, from butcher-vita's rewriter/Redirect.cs.
// - Prepend: at a method's start, run once on entry.
// - InsertBeforeRetarget: before a statement, as part of it (branches to it and handler bounds there take in
//   the inserted code); used for a conversion of the value a store stores.
// - InsertAfter: after an instruction, with its value on the stack.
partial class MrbRewriter
{
    static void WidenBranches(MethodBody body)
    {
        var longForms = new Dictionary<Code, OpCode>
        {
            { Code.Br_S, OpCodes.Br }, { Code.Brfalse_S, OpCodes.Brfalse }, { Code.Brtrue_S, OpCodes.Brtrue },
            { Code.Beq_S, OpCodes.Beq }, { Code.Bne_Un_S, OpCodes.Bne_Un }, { Code.Bge_S, OpCodes.Bge },
            { Code.Bge_Un_S, OpCodes.Bge_Un }, { Code.Bgt_S, OpCodes.Bgt }, { Code.Bgt_Un_S, OpCodes.Bgt_Un },
            { Code.Ble_S, OpCodes.Ble }, { Code.Ble_Un_S, OpCodes.Ble_Un }, { Code.Blt_S, OpCodes.Blt },
            { Code.Blt_Un_S, OpCodes.Blt_Un }, { Code.Leave_S, OpCodes.Leave },
        };
        OpCode wide;
        foreach (Instruction instruction in body.Instructions)
            if (longForms.TryGetValue(instruction.OpCode.Code, out wide)) instruction.OpCode = wide;
    }

    static void Prepend(MethodDefinition method, params Instruction[] added)
    {
        InsertBefore(method.Body.GetILProcessor(), method.Body.Instructions[0], added);
    }

    static void InsertBefore(ILProcessor il, Instruction anchor, params Instruction[] added)
    {
        foreach (Instruction instruction in added) il.InsertBefore(anchor, instruction);
    }

    static void InsertAfter(ILProcessor il, Instruction anchor, params Instruction[] added)
    {
        foreach (Instruction instruction in added)
        {
            il.InsertAfter(anchor, instruction);
            anchor = instruction;
        }
    }

    // Inserts instructions before an existing one; branches and handlers that pointed at it point at the
    // first inserted instruction instead.
    static void InsertBeforeRetarget(MethodDefinition method, Instruction anchor, params Instruction[] added)
    {
        InsertBefore(method.Body.GetILProcessor(), anchor, added);
        foreach (Instruction instruction in method.Body.Instructions)
        {
            if (instruction.Operand == anchor && !added.Contains(instruction)) instruction.Operand = added[0];
            var targets = instruction.Operand as Instruction[];
            if (targets != null)
                for (int i = 0; i < targets.Length; i++) if (targets[i] == anchor) targets[i] = added[0];
        }
        foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
        {
            if (handler.TryStart == anchor) handler.TryStart = added[0];
            if (handler.TryEnd == anchor) handler.TryEnd = added[0];
            if (handler.HandlerStart == anchor) handler.HandlerStart = added[0];
            if (handler.HandlerEnd == anchor) handler.HandlerEnd = added[0];
            if (handler.FilterStart == anchor) handler.FilterStart = added[0];
        }
    }

    // Inserts code before each ret (branches to a ret run it too); the number of rets.
    static int BeforeRets(MethodDefinition method, Func<Instruction[]> code)
    {
        Instruction[] rets = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
        foreach (Instruction ret in rets) InsertBeforeRetarget(method, ret, code());
        return rets.Length;
    }

    // Starts a void method with a test that returns at once: the test leaves a bool, and the method returns
    // (by its last ret) when it is true (exitWhen brtrue) or false (brfalse).
    static void ReturnAtStartIf(MethodDefinition method, OpCode exitWhen, params Instruction[] test)
    {
        if (method.ReturnType.MetadataType != MetadataType.Void) throw new InvalidOperationException(method.FullName + " returns a value");
        Instruction ret = method.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
        Prepend(method, test.Concat(new[] { Instruction.Create(exitWhen, ret) }).ToArray());
    }

    // Whether an instruction names the method <type>::<name>, the type by full name.
    static bool Calls(Instruction instruction, string type, string name)
    {
        var called = instruction.Operand as MethodReference;
        return called != null && called.Name == name && called.DeclaringType.FullName == type;
    }

    static bool HasParameters(MethodReference method, params string[] types)
    {
        return method.Parameters.Count == types.Length &&
               method.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(types);
    }

    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (TypeDefinition type in types)
        {
            yield return type;
            foreach (TypeDefinition nested in AllTypes(type.NestedTypes)) yield return nested;
        }
    }

    static IEnumerable<MethodDefinition> Bodies(ModuleDefinition module)
    {
        return AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.HasBody);
    }

    // The type a nested type is nested in at the top, or the type itself: a rule for a type also covers its
    // closures and iterators.
    static TypeDefinition OuterType(TypeDefinition type)
    {
        while (type.DeclaringType != null) type = type.DeclaringType;
        return type;
    }
}
