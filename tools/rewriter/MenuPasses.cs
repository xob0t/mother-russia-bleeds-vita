using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The menus' pass (MrbCompat Menus, tools/compat/Menus.cs; docs/menus.md): what only a PC has leaves the
// main menu, the pause menu and their options on the PS Vita.
partial class MrbRewriter
{
    // - Menu.Start and PauseMenu.Start end with Menus.MainMenu(this) / Menus.PauseMenu(this), which hide the
    //   PC's items, move the rest up and relink the navigation.
    // - FillControlPanel (CONTROLS' submit, which fills the keyboard remapping screen) ends with
    //   "if (Menus.MoveListOnly()) FillMoveList();" in both, so CONTROLS opens on the move list;
    //   CancelControlsPanel (the move list's cancel and Left, which went back to the remapping screen) starts
    //   with "if (Menus.MoveListOnly()) { Menus.CloseMoveList(this); return; }".
    // - The same two places read rewired_players[i].controllers.joystickCount: those reads go to
    //   Menus.JoystickCount(controllers), which counts only joysticks in a Unity slot with a name (the PS Vita
    //   player reports four slots, three of them empty, and Rewired makes a joystick of each).
    // - GameLoader's "PRESS_OPTIONS" (the Sony prompt) goes through Menus.PromptKey.
    // - Remapping.GetKeyboardAssignement's answers in Menu.ShowPlayers (the player selection's slots, an
    //   iterator) and GameManager.CheckPlayerSelections (the levels' "press start" prompts) go through
    //   Menus.KeyboardPlayer, so the keyboard maps open no slot on the PS Vita.
    static int PatchMenus(ModuleDefinition module)
    {
        TypeDefinition menu = GameType(module, "Menu");
        TypeDefinition pause = GameType(module, "PauseMenu");
        TypeDefinition manager = GameType(module, "GameManager");
        if (menu == null || pause == null || manager == null) return 0;
        MethodReference moveListOnly = CompatMethod(module, "Menus", "MoveListOnly");
        int count = 0;

        foreach (var hook in new[] { Tuple.Create(menu, "MainMenu"), Tuple.Create(pause, "PauseMenu") })
        {
            MethodDefinition start = MenuMethod(hook.Item1, "Start");
            MethodReference rule = CompatMethod(module, "Menus", hook.Item2);
            int rets = BeforeRets(start, () => new[] { Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, rule) });
            Count("menus " + hook.Item1.Name + ".Start", rets);
            count += rets;
        }

        foreach (TypeDefinition type in new[] { menu, pause })
        {
            MethodDefinition fill = MenuMethod(type, "FillControlPanel");
            MethodReference moveList = MenuMethod(type, "FillMoveList");
            int fills = 0;
            foreach (Instruction ret in fill.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
            {
                InsertBeforeRetarget(fill, ret, Instruction.Create(OpCodes.Call, moveListOnly), Instruction.Create(OpCodes.Brfalse, ret),
                                     Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, moveList));
                fills++;
            }
            Count("menus " + type.Name + ".FillControlPanel", fills);

            MethodDefinition cancel = MenuMethod(type, "CancelControlsPanel");
            Instruction first = cancel.Body.Instructions[0];
            Prepend(cancel, Instruction.Create(OpCodes.Call, moveListOnly), Instruction.Create(OpCodes.Brfalse, first),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, CompatMethod(module, "Menus", "CloseMoveList")),
                    Instruction.Create(OpCodes.Ret));
            Count("menus " + type.Name + ".CancelControlsPanel", 1);
            count += fills + 1;
        }

        MethodReference keyboardPlayer = CompatMethod(module, "Menus", "KeyboardPlayer");
        MethodReference joystickCount = CompatMethod(module, "Menus", "JoystickCount");
        int slots = 0, prompts = 0, slotPads = 0, promptPads = 0;
        foreach (MethodDefinition method in Bodies(module))
        {
            bool showPlayers = OuterType(method.DeclaringType) == menu && method.DeclaringType != menu && method.DeclaringType.Name.Contains("ShowPlayers");
            bool checkPlayers = method.DeclaringType == manager && method.Name == "CheckPlayerSelections";
            if (!showPlayers && !checkPlayers) continue;
            foreach (Instruction call in method.Body.Instructions.Where(i => Calls(i, "Remapping", "GetKeyboardAssignement")).ToArray())
            {
                InsertAfter(method.Body.GetILProcessor(), call, Instruction.Create(OpCodes.Call, keyboardPlayer));
                if (showPlayers) slots++;
                else prompts++;
            }
            foreach (Instruction call in method.Body.Instructions.Where(i => Calls(i, "Rewired.Player/ControllerHelper", "get_joystickCount")).ToArray())
            {
                call.OpCode = OpCodes.Call;
                call.Operand = joystickCount;
                if (showPlayers) slotPads++;
                else promptPads++;
            }
        }
        if (slotPads != 1 || promptPads != 1)
            throw new InvalidOperationException("joystickCount: " + slotPads + " reads in Menu.ShowPlayers, " + promptPads + " in CheckPlayerSelections (not 1 each)");
        Count("menus Menu.ShowPlayers pads", slotPads);
        Count("menus GameManager.CheckPlayerSelections pads", promptPads);

        // The loading screen asks for OPTIONS when the prompts are Sony's (the PS4's button): GameLoader's two
        // "PRESS_OPTIONS" keys go through Menus.PromptKey, which gives PRESS_START on the PS Vita.
        TypeDefinition loader = GameType(module, "GameLoader");
        if (loader == null) return 0;
        MethodReference promptKey = CompatMethod(module, "Menus", "PromptKey");
        int keys = 0;
        foreach (MethodDefinition method in Bodies(module).Where(m => OuterType(m.DeclaringType) == loader))
            foreach (Instruction load in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "PRESS_OPTIONS").ToArray())
            {
                InsertAfter(method.Body.GetILProcessor(), load, Instruction.Create(OpCodes.Call, promptKey));
                keys++;
            }
        if (keys != 2) throw new InvalidOperationException("GameLoader: " + keys + " PRESS_OPTIONS keys, not 2");
        Count("menus GameLoader PRESS_OPTIONS", keys);
        count += slotPads + promptPads + keys;
        // ShowPlayers: (j + 1 == map 0's player || map 1's) for the joystick loop, again for the keyboard loop;
        // CheckPlayerSelections: map 0's and map 1's player.
        if (slots != 4 || prompts != 2)
            throw new InvalidOperationException("GetKeyboardAssignement: " + slots + " calls in Menu.ShowPlayers (not 4), " + prompts + " in CheckPlayerSelections (not 2)");
        Count("menus Menu.ShowPlayers keyboard players", slots);
        Count("menus GameManager.CheckPlayerSelections keyboard players", prompts);
        return count + slots + prompts;
    }

    // The type's only parameterless method of that name.
    static MethodDefinition MenuMethod(TypeDefinition type, string name)
    {
        return type.Methods.Single(m => m.Name == name && m.Parameters.Count == 0 && m.HasBody);
    }
}
