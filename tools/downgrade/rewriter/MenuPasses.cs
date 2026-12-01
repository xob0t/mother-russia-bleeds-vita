using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The menus' pass (MrbCompat Menus, tools/compat/Menus.cs; docs/menus.md): what only a PC has leaves the
// main menu, the pause menu and their options on the PS Vita.
partial class DowngradeAssemblies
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
    // - The options' FULLSCREEN row becomes the 30 FPS LOCK (PatchFpsLockRow below).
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

        count += PatchFpsLockRow(module, menu, pause);
        count += PatchSinglePlayer(module, menu);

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

    // The options' FULLSCREEN row is the 30 FPS LOCK on the PS Vita (Menus.OptionTexts, Menus.SwitchOption, FpsLock):
    // - Menu.SwitchOptions and PauseMenu.SwitchOptions go on, after their first statement (transition_time = 0.5),
    //   with "if (Menus.SwitchOption(this, go, dir)) return;".
    // - PauseMenu.InitTexts ends with Menus.OptionTexts(this).
    // - Menu.Update sets the options' texts in its "if (!initialized)" block, which ends where "if (!SplashScreen.done)
    //   return;" starts: Menus.OptionTexts(this) goes before that test, without taking in the branch from
    //   "initialized" (so it runs once per text setup, not every frame).
    static int PatchFpsLockRow(ModuleDefinition module, TypeDefinition menu, TypeDefinition pause)
    {
        MethodReference texts = CompatMethod(module, "Menus", "OptionTexts");
        MethodReference option = CompatMethod(module, "Menus", "SwitchOption");
        foreach (TypeDefinition type in new[] { menu, pause })
        {
            MethodDefinition switchOptions = type.Methods.Single(m => m.Name == "SwitchOptions" && m.HasBody &&
                                                                       HasParameters(m, "UnityEngine.GameObject", "System.Int32"));
            Instruction store = switchOptions.Body.Instructions.First(i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "transition_time");
            if (switchOptions.Body.Instructions.IndexOf(store) > 3)
                throw new InvalidOperationException(type.Name + ".SwitchOptions doesn't start with transition_time = 0.5");
            InsertAfter(switchOptions.Body.GetILProcessor(), store,
                        Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldarg_2),
                        Instruction.Create(OpCodes.Call, option), Instruction.Create(OpCodes.Brfalse, store.Next),
                        Instruction.Create(OpCodes.Ret));
            Count("menus " + type.Name + ".SwitchOptions 30 fps lock", 1);
        }

        MethodDefinition initTexts = MenuMethod(pause, "InitTexts");
        int rets = BeforeRets(initTexts, () => new[] { Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, texts) });
        Count("menus PauseMenu.InitTexts 30 fps lock texts", rets);

        MethodDefinition update = MenuMethod(menu, "Update");
        Instruction splash = update.Body.Instructions.First(i => i.OpCode == OpCodes.Ldsfld && ((FieldReference)i.Operand).DeclaringType.Name == "SplashScreen" &&
                                                                  ((FieldReference)i.Operand).Name == "done");
        Instruction[] branches = update.Body.Instructions.Where(i => i.Operand == splash).ToArray();
        if (branches.Length != 1 || branches[0].Previous.OpCode != OpCodes.Ldfld || ((FieldReference)branches[0].Previous.Operand).Name != "initialized")
            throw new InvalidOperationException("Menu.Update: SplashScreen.done isn't the end of the initialized block (" + branches.Length + " branches to it)");
        InsertBefore(update.Body.GetILProcessor(), splash, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, texts));
        Count("menus Menu.Update 30 fps lock texts", 1);
        return 3 + rets;
    }

    // One player on the PS Vita (Menus.NoBot, Menus.BotPrompt; docs/menus.md "Players"): bots only in VERSUS.
    // - Menu.AddBot (Triangle on the player selection screen) starts with "if (Menus.NoBot(this)) return;".
    // - Menu.Update's game_players[0]...FindChild("PressY").gameObject.SetActive(true) (the ADD BOT prompt shown
    //   once every player is ready) gets Menus.BotPrompt(true, this) as its value.
    static int PatchSinglePlayer(ModuleDefinition module, TypeDefinition menu)
    {
        MethodDefinition addBot = MenuMethod(menu, "AddBot");
        Instruction first = addBot.Body.Instructions[0];
        Prepend(addBot, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, CompatMethod(module, "Menus", "NoBot")),
                Instruction.Create(OpCodes.Brfalse, first), Instruction.Create(OpCodes.Ret));
        Count("menus Menu.AddBot single player", 1);

        MethodDefinition update = MenuMethod(menu, "Update");
        MethodReference botPrompt = CompatMethod(module, "Menus", "BotPrompt");
        int prompts = 0;
        foreach (Instruction name in update.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "PressY").ToArray())
        {
            Instruction set = name;
            for (int k = 0; k < 6 && set != null && !Calls(set, "UnityEngine.GameObject", "SetActive"); k++) set = set.Next;
            if (set == null || !Calls(set, "UnityEngine.GameObject", "SetActive") || set.Previous.OpCode != OpCodes.Ldc_I4_1) continue;
            InsertAfter(update.Body.GetILProcessor(), set.Previous, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, botPrompt));
            prompts++;
        }
        if (prompts != 1) throw new InvalidOperationException("Menu.Update: " + prompts + " PressY SetActive(true) calls, not 1");
        Count("menus Menu.Update ADD BOT prompt", prompts);
        return 1 + prompts;
    }

    // The type's only parameterless method of that name.
    static MethodDefinition MenuMethod(TypeDefinition type, string name)
    {
        return type.Methods.Single(m => m.Name == name && m.Parameters.Count == 0 && m.HasBody);
    }
}
