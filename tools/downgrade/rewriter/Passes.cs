using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The passes (MrbRewriter.Passes lists them in order). Each sends a game call through a MrbCompat rule
// (tools/compat), which keeps the game's behaviour off the PS Vita.
partial class DowngradeAssemblies
{
    // ---- rewired ------------------------------------------------------------------------------------------
    // PatchRewiredPlatform comes from kit:rewriter/Patches.cs.

    // Rewired's Unity input helper (obfuscated in this Rewired_Core; huntdown-vita's names it
    // UnityInputHelper) reads each joystick axis and button by name through Input.GetAxis, GetAxisRaw and
    // GetButton, for 11 slots of 29 axes and 20 buttons, each frame. Its three readers, instance methods
    // (int joystick, int axis or button) with a 1-based joystick, start with
    //   if (!RewiredInput.Polled(joystick, axis)) return 0;   (the button reader: Polled(joystick, 0), false)
    // (compat/Rewired.cs). The type is found by what it does, not by its obfuscated name: the one type
    // whose (int, int) methods call Input.GetAxis(string), GetAxisRaw(string) and GetButton(string).
    static int SkipEmptyJoystickAxes(ModuleDefinition module)
    {
        if (module.Assembly.Name.Name != "Rewired_Core") return 0;
        Func<MethodDefinition, string, bool> reads = (method, input) =>
            method.HasBody && HasParameters(method, "System.Int32", "System.Int32") &&
            method.Body.Instructions.Any(i => Calls(i, "UnityEngine.Input", input) && HasParameters((MethodReference)i.Operand, "System.String"));
        TypeDefinition[] helpers = AllTypes(module.Types)
            .Where(t => t.Methods.Any(m => reads(m, "GetAxis")) && t.Methods.Any(m => reads(m, "GetAxisRaw")) && t.Methods.Any(m => reads(m, "GetButton")))
            .ToArray();
        Count("rewired Unity input helper", helpers.Length);
        if (helpers.Length != 1) throw new InvalidOperationException(helpers.Length + " Unity input helpers in Rewired_Core, not 1");
        TypeDefinition helper = helpers[0];
        MethodReference polled = CompatMethod(module, "RewiredInput", "Polled");
        int count = 0;
        foreach (string input in new[] { "GetAxis", "GetAxisRaw", "GetButton" })
        {
            MethodDefinition method = helper.Methods.Single(m => reads(m, input));
            bool button = input == "GetButton";
            if (method.IsStatic || method.ReturnType.MetadataType != (button ? MetadataType.Boolean : MetadataType.Single))
                throw new InvalidOperationException(method.FullName + ": not the reader expected");
            Instruction first = method.Body.Instructions[0];
            Prepend(method,
                    Instruction.Create(OpCodes.Ldarg, method.Parameters[0]),
                    button ? Instruction.Create(OpCodes.Ldc_I4_0) : Instruction.Create(OpCodes.Ldarg, method.Parameters[1]),
                    Instruction.Create(OpCodes.Call, polled),
                    Instruction.Create(OpCodes.Brtrue, first),
                    button ? Instruction.Create(OpCodes.Ldc_I4_0) : Instruction.Create(OpCodes.Ldc_R4, 0f),
                    Instruction.Create(OpCodes.Ret));
            count++;
        }
        report.Add("Rewired's Unity input helper is " + helper.FullName);
        return count;
    }

    // Rewired's Unity mouse (UnityUnifiedMouseSource.UpdateMouseInputData: Input.GetAxisRaw and GetButton of
    // the mouse's axes and buttons each frame) returns at once where RewiredInput.Trimmed says so: the PS
    // Vita has no mouse (huntdown-vita skips its Rewired's mouse the same way). The keyboard goes off at run
    // time instead (MrbCompat RewiredTrim, ReInput.controllers.keyboardEnabled). Huntdown's FixedUpdate cut
    // isn't needed: this InputManager_Base.FixedUpdate already returns when the update loop (Update only)
    // leaves it out.
    static int SkipUnityMouse(ModuleDefinition module)
    {
        TypeDefinition mouse = GameType(module, "Rewired.UnityUnifiedMouseSource");
        if (mouse == null) return 0;
        MethodDefinition update = mouse.Methods.Single(m => m.Name == "UpdateMouseInputData" && m.Parameters.Count == 1);
        ReturnAtStartIf(update, OpCodes.Brtrue, Instruction.Create(OpCodes.Call, CompatMethod(module, "RewiredInput", "SkipMouse")));
        return 1;
    }

    // ---- steam --------------------------------------------------------------------------------------------

    // Steamworks.NET (namespace Steamworks, in firstpass) calls CSteamworks, steam_api and
    // sdkencryptedappticket through 860 P/Invokes, and kernel32 in DllCheck: none exists on the PS Vita, and
    // a call would throw DllNotFoundException (SteamManager.Awake answers that with Application.Quit). Each
    // P/Invoke becomes an ordinary method returning its default (false, 0, null, ""; out parameters zeroed),
    // as butcher-vita's StubAssembly does: SteamAPI.Init returns false, SteamManager.Initialized stays false,
    // and nothing loads a native library. The managed wrappers stay as they are.
    static int StubSteamworks(ModuleDefinition module)
    {
        int count = 0;
        foreach (TypeDefinition type in AllTypes(module.Types).Where(t => OuterType(t).Namespace == "Steamworks"))
            foreach (MethodDefinition method in type.Methods.Where(m => m.IsPInvokeImpl))
            {
                method.PInvokeInfo = null;
                method.IsPInvokeImpl = false;
                method.IsPreserveSig = false;
                method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
                Stub(method);
                count++;
            }
        return count;
    }

    // A body that returns the method's default value.
    static void Stub(MethodDefinition method)
    {
        var body = new MethodBody(method);
        method.Body = body;
        ILProcessor il = body.GetILProcessor();
        foreach (ParameterDefinition parameter in method.Parameters)
        {
            if (!parameter.IsOut || !(parameter.ParameterType is ByReferenceType)) continue;
            il.Emit(OpCodes.Ldarg, parameter);
            il.Emit(OpCodes.Initobj, ((ByReferenceType)parameter.ParameterType).ElementType);
        }
        TypeReference returns = method.ReturnType;
        if (returns.IsByReference) throw new InvalidOperationException(method.FullName + " returns by reference");
        if (returns.MetadataType == MetadataType.String) il.Emit(OpCodes.Ldstr, "");
        else if (returns.IsValueType || returns.IsGenericParameter)
        {
            var local = new VariableDefinition(returns);
            body.Variables.Add(local);
            body.InitLocals = true;
            il.Emit(OpCodes.Ldloca, local);
            il.Emit(OpCodes.Initobj, returns);
            il.Emit(OpCodes.Ldloc, local);
        }
        else if (returns.MetadataType != MetadataType.Void) il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }

    // Toolbox.Awake adds the game's Steam layer (PlatformManager) only if File.Exists finds steam_api.dll,
    // steam_api64.dll, CSteamworks.bundle, libsteam_api.so or libsteam_api.dylib in the working directory.
    // Those five calls go to MrbCompat Steam.LibraryExists, false on the PS Vita: the game runs in its own
    // Steam-free mode (no PlatformManager; Toolbox guards every achievement, leaderboard and online call
    // with platformManager != null). No scene or prefab has PlatformManager, SteamManager or SteamScript.
    static int GateSteamLibrary(ModuleDefinition module)
    {
        TypeDefinition toolbox = GameType(module, "Toolbox");
        if (toolbox == null) return 0;
        MethodDefinition awake = toolbox.Methods.Single(m => m.Name == "Awake");
        MethodReference exists = CompatMethod(module, "Steam", "LibraryExists");
        int count = 0;
        foreach (Instruction call in awake.Body.Instructions.Where(i => Calls(i, "System.IO.File", "Exists")))
        {
            var name = call.Previous.Operand as string;
            if (call.Previous.OpCode != OpCodes.Ldstr || name == null || !name.ToLowerInvariant().Contains("steam"))
                throw new InvalidOperationException("Toolbox.Awake: File.Exists of something other than Steam's library: " + call.Previous);
            call.Operand = exists;
            count++;
        }
        if (count != 5) throw new InvalidOperationException("Toolbox.Awake checks " + count + " Steam library names, not 5");
        return count;
    }

    // ---- saves --------------------------------------------------------------------------------------------

    // SaveData.Save and Load open "Savegame.nekro" in the working directory: on the PS Vita that is app0:,
    // read-only. The two File.Open calls go to MrbCompat Saves.Open, which puts a relative path in
    // ux0:data/MRB there. The game's format stays (BinaryFormatter of SaveData: settings, stats,
    // achievements, unlocked levels and syringes). Its PS4 code (SavePS4UsingPlayerPrefs) is left unused: it
    // saves only the settings, stats and achievements.
    static int RouteSaveFiles(ModuleDefinition module)
    {
        TypeDefinition save = GameType(module, "SaveData");
        if (save == null) return 0;
        MethodReference open = CompatMethod(module, "Saves", "Open");
        int count = 0;
        foreach (MethodDefinition method in save.Methods.Where(m => m.HasBody))
            foreach (Instruction call in method.Body.Instructions.Where(i => Calls(i, "System.IO.File", "Open")))
            {
                if (!HasParameters((MethodReference)call.Operand, "System.String", "System.IO.FileMode", "System.IO.FileAccess", "System.IO.FileShare"))
                    throw new InvalidOperationException(method.FullName + ": File.Open overload " + call.Operand);
                call.Operand = open;
                count++;
            }
        if (count != 2) throw new InvalidOperationException("SaveData opens its file at " + count + " sites, not 2");
        // Route VersionDeserializationBinder.BindToType to MrbCompat.Saves.BindToType so Mono 2.0
        // EqualityComparer`1+DefaultComparer entries in existing Unity 5.3 Savegame.nekro files deserialize cleanly.
        TypeDefinition binder = GameType(module, "VersionDeserializationBinder");
        MethodDefinition bind = binder != null ? binder.Methods.FirstOrDefault(m => m.Name == "BindToType" && m.HasBody) : null;
        if (bind != null)
        {
            MethodReference helper = CompatMethod(module, "Saves", "BindToType");
            bind.Body.ExceptionHandlers.Clear();
            bind.Body.Variables.Clear();
            bind.Body.Instructions.Clear();
            ILProcessor il = bind.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_1));
            il.Append(il.Create(OpCodes.Ldarg_2));
            il.Append(il.Create(OpCodes.Call, helper));
            il.Append(il.Create(OpCodes.Ret));
            count++;
        }
        return count;
    }

    // ---- trophies -----------------------------------------------------------------------------------------

    // Route Toolbox.SetAchievement(AchievementType, bool) and Toolbox.CheckAchievements(Dictionary<AchievementType, bool>)
    // to MrbCompat.TrophySync -> MrbCompat.Trophies.Unlock so unlocks during play and achievements restored from
    // Savegame.nekro unlock PS Vita trophies (deduplicated against the console's trophy database; no-op on Windows).
    static int RouteAchievements(ModuleDefinition module)
    {
        TypeDefinition toolbox = GameType(module, "Toolbox");
        if (toolbox == null) return 0;
        int count = 0;

        MethodDefinition setAch = toolbox.Methods.SingleOrDefault(m =>
            m.Name == "SetAchievement" && m.HasBody && m.IsStatic && m.Parameters.Count >= 1 &&
            m.Parameters[0].ParameterType.Name == "AchievementType");
        if (setAch != null)
        {
            TypeReference achType = setAch.Parameters[0].ParameterType;
            MethodReference unlock = CompatMethod(module, "TrophySync", "Unlock");
            Prepend(setAch,
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Box, achType),
                    Instruction.Create(OpCodes.Call, unlock));
            count++;
        }

        MethodDefinition checkAch = toolbox.Methods.SingleOrDefault(m =>
            m.Name == "CheckAchievements" && m.HasBody && !m.IsStatic && m.Parameters.Count == 1);
        if (checkAch != null)
        {
            MethodReference syncDict = CompatMethod(module, "TrophySync", "SyncDict");
            Prepend(checkAch,
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Call, syncDict));
            count++;
        }

        Count("trophies Toolbox hooks", count);
        return count;
    }

    // ---- platform -----------------------------------------------------------------------------------------
    // Screen.SetResolution and Screen.set_fullScreen go through kit:rewriter/Redirect.cs -> kit:compat/Window.cs.

    // MovieTexture isn't in the PS Vita player's UnityEngine: Assembly-CSharp's references to it (SplashScreen
    // and its DisplayVideo coroutine, which play the publisher's and developer's logo videos) would fail the
    // PS Vita build's linker. Its calls go to MrbCompat Movies (Play, audioClip, duration by reflection off
    // the PS Vita); then the type reference itself is renamed to its base, Texture, which retypes the
    // movies field to Texture[] (same serialized name: the scene's references still load where
    // MovieTexture exists). On the PS Vita no movie loads and SplashScreen.Start skips to the menu (its own
    // "movies[0] == null" case). Playing them there would take PSVitaVideoPlayer and an MP4 of each.
    static readonly Dictionary<string, string> MovieCalls = new Dictionary<string, string>
    {
        { "Play", "Play" }, { "Stop", "Stop" }, { "get_audioClip", "AudioClip" }, { "get_duration", "Duration" }, { "get_isPlaying", "IsPlaying" },
    };

    static int ReplaceMovieTexture(ModuleDefinition module)
    {
        const string movie = "UnityEngine.MovieTexture";
        int calls = 0;
        foreach (MethodDefinition method in Bodies(module))
            foreach (Instruction call in method.Body.Instructions)
            {
                var called = call.Operand as MethodReference;
                if (called == null || called.DeclaringType.FullName != movie) continue;
                string replacement;
                if (!MovieCalls.TryGetValue(called.Name, out replacement) || called.Parameters.Count != 0)
                {
                    Problem(module, "MovieTexture member without a MrbCompat Movies rule: " + called.FullName + " in " + method.FullName);
                    continue;
                }
                call.OpCode = OpCodes.Call;
                call.Operand = CompatMethod(module, "Movies", replacement);
                calls++;
            }
        foreach (MemberReference member in module.GetMemberReferences())
            if (member.DeclaringType.FullName == movie)
            {
                bool used = Bodies(module).Any(m => m.Body.Instructions.Any(i => i.Operand == member));
                if (used) Problem(module, "MovieTexture member left: " + member.FullName);
            }
        int types = 0;
        foreach (TypeReference type in module.GetTypeReferences().Where(t => t.FullName == movie).ToArray())
        {
            type.Name = "Texture";
            types++;
        }
        Count("platform MovieTexture calls", calls);
        Count("platform MovieTexture type", types);
        return calls + types;
    }

    // ---- prompts ------------------------------------------------------------------------------------------

    // The button prompt set (Iconbank.Category): Iconbank.CheckCategory sets input_category to SONY only
    // for a joystick named "PS3", "PS4", "Sony" or "Wireless Controller", else XBOX; GetIcon then prefers
    // KEYBOARD whenever a player has a keyboard map on (Player1 has, by default); Menu, PauseMenu (the move
    // lists' controls panel) and GameLoader (the loading screen's tips) read input_category directly. On
    // the PS Vita every NONE, KEYBOARD or XBOX goes to SONY (MrbCompat Prompts.Category), so the game's
    // Sony prompts from its PS4 release show:
    // - each read of input_category in Assembly-CSharp is followed by Prompts.Category;
    // - GetIcon starts with category = Prompts.Category(category), so its NONE (use the detected set) is SONY
    //   there, and GetIcon takes its "explicit category" branch (trophy categories pass through).
    static int PatchPromptCategory(ModuleDefinition module)
    {
        TypeDefinition bank = GameType(module, "Iconbank");
        if (bank == null) return 0;
        MethodReference category = CompatMethod(module, "Prompts", "Category");
        int reads = 0;
        foreach (MethodDefinition method in Bodies(module))
            foreach (Instruction load in method.Body.Instructions.ToArray())
            {
                var field = load.Operand as FieldReference;
                if (field == null || field.Name != "input_category" || field.DeclaringType.FullName != "Iconbank") continue;
                if (load.OpCode == OpCodes.Ldflda)
                {
                    Problem(module, "address of Iconbank.input_category taken in " + method.FullName);
                    continue;
                }
                if (load.OpCode != OpCodes.Ldfld) continue;
                InsertAfter(method.Body.GetILProcessor(), load, Instruction.Create(OpCodes.Call, category));
                reads++;
            }
        MethodDefinition getIcon = bank.Methods.Single(m => m.Name == "GetIcon");
        ParameterDefinition parameter = getIcon.Parameters.Single(p => p.ParameterType.FullName == "Iconbank/Category");
        Prepend(getIcon, Instruction.Create(OpCodes.Ldarg, parameter), Instruction.Create(OpCodes.Call, category),
                Instruction.Create(OpCodes.Starg, parameter));
        Count("prompts input_category reads", reads);
        return reads + 1;
    }

    // GameManager.GetButtonName(button, player, only_keyboard) names the element a player's map puts an action
    // on, falling back to the keyboard maps' key names: the key the prompts look up in Iconbank's Sony set. On the
    // PS Vita that missed (keyboard names, "Jump" for players without a map: white boxes). Each return goes
    // through MrbCompat Prompts.ButtonName(name, button, only_keyboard), which on the PS Vita answers the Sony
    // set's key for the action from its own table (compat/Game.cs).
    // GameLoader's loading screen says "Press Options" (language key PRESS_OPTIONS) when the set is Sony's: each
    // of its two PRESS_OPTIONS keys goes through Prompts.TextKey, PRESS_START on the PS Vita.
    static int PatchPromptNames(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "GameManager");
        TypeDefinition loader = GameType(module, "GameLoader");
        if (manager == null || loader == null) return 0;
        MethodDefinition method = manager.Methods.Single(m => m.Name == "GetButtonName" && m.IsStatic &&
                                                              HasParameters(m, "System.String", "System.Int32", "System.Boolean"));
        MethodReference name = CompatMethod(module, "Prompts", "ButtonName");
        int rets = BeforeRets(method, () => new[]
        {
            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_2), Instruction.Create(OpCodes.Call, name),
        });
        Count("prompts GetButtonName returns", rets);
        MethodReference textKey = CompatMethod(module, "Prompts", "TextKey");
        int keys = 0;
        foreach (MethodDefinition body in AllTypes(new[] { loader }).SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (Instruction load in body.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "PRESS_OPTIONS").ToArray())
            {
                InsertAfter(body.Body.GetILProcessor(), load, Instruction.Create(OpCodes.Call, textKey));
                keys++;
            }
        Count("prompts GameLoader PRESS_OPTIONS", keys);
        return rets + keys;
    }

    // CameraZoom.OnPostRender (the flashbang's after-image: a full-screen ReadPixels into a new texture, shown over
    // the scene; the only ReadPixels in the game) starts with "if (Flash.SkipCapture()) return;" (compat/Game.cs):
    // on the PS Vita the flash is the camera's Levels wash-out alone.
    static int PatchFlashCapture(ModuleDefinition module)
    {
        TypeDefinition zoom = GameType(module, "CameraZoom");
        if (zoom == null) return 0;
        MethodDefinition post = zoom.Methods.Single(m => m.Name == "OnPostRender" && m.Parameters.Count == 0);
        if (!post.Body.Instructions.Any(i => Calls(i, "UnityEngine.Texture2D", "ReadPixels")))
            throw new InvalidOperationException("CameraZoom.OnPostRender no longer reads the screen back");
        ReturnAtStartIf(post, OpCodes.Brtrue, Instruction.Create(OpCodes.Call, CompatMethod(module, "Flash", "SkipCapture")));
        return 1;
    }

    // ---- the game's own null reads ---------------------------------------------------------------------------

    // Null reads the PC game survives as exceptions, by the hundred a sweep (MrbCompat Guards, compat/Guards.cs):
    // - Language.GetData(key) does data.FindByKey(key).GetText(...) inside a try whose catch answers "": a key the
    //   language data lacks (FindByKey null) threw on every call. It now starts with
    //   "if (data == null || data.FindByKey(key) == null) { Guards.MissingText(key); return ""; }".
    // - Enemy.ManageAI's branch for an AI action change reads player_target_script.enemies_detected right after
    //   DetectTarget(): player_target_script (the first player, set where an enemy picks players as targets) is null
    //   for the enemies that don't, such as allies, and the read threw each time their action changed (271 times in
    //   a minute of level 6-2 on the PC; traced to that instruction, IL_13a0). The exception ended the AI step there;
    //   now "if (player_target_script == null) { Guards.Hit(...); return; }" does.
    static int GuardGameNulls(ModuleDefinition module)
    {
        TypeDefinition language = GameType(module, "Language");
        TypeDefinition enemy = GameType(module, "Enemy");
        TypeDefinition traduction = GameType(module, "Traduction");
        if (language == null || enemy == null || traduction == null) return 0;

        MethodDefinition getData = language.Methods.Single(m => m.Name == "GetData" && HasParameters(m, "System.String"));
        FieldDefinition data = language.Fields.Single(f => f.Name == "data");
        MethodDefinition findByKey = traduction.Methods.Single(m => m.Name == "FindByKey" && HasParameters(m, "System.String"));
        Instruction first = getData.Body.Instructions[0];
        Instruction miss = Instruction.Create(OpCodes.Ldarg_1);
        Prepend(getData,
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, data), Instruction.Create(OpCodes.Brfalse, miss),
                Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, data), Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Callvirt, findByKey), Instruction.Create(OpCodes.Brtrue, first),
                miss, Instruction.Create(OpCodes.Call, CompatMethod(module, "Guards", "MissingText")),
                Instruction.Create(OpCodes.Ldstr, ""), Instruction.Create(OpCodes.Ret));
        Count("guards Language.GetData", 1);

        MethodDefinition manageAI = enemy.Methods.Single(m => m.Name == "ManageAI" && m.Parameters.Count == 0);
        FieldDefinition playerTarget = enemy.Fields.Single(f => f.Name == "player_target_script");
        Instruction[] reads = manageAI.Body.Instructions.Where(i =>
            i.OpCode == OpCodes.Ldfld && i.Operand == playerTarget && i.Previous.OpCode == OpCodes.Ldarg_0 &&
            i.Previous.Previous != null && Calls(i.Previous.Previous, "Enemy", "DetectTarget") &&
            i.Next.OpCode == OpCodes.Ldfld && ((FieldReference)i.Next.Operand).Name == "enemies_detected").ToArray();
        if (reads.Length != 1) throw new InvalidOperationException("Enemy.ManageAI: " + reads.Length + " DetectTarget(); player_target_script.enemies_detected reads, not 1");
        Instruction statement = reads[0].Previous;
        Instruction carryOn = Instruction.Create(OpCodes.Nop);
        InsertBeforeRetarget(manageAI, statement,
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, playerTarget), Instruction.Create(OpCodes.Brtrue, carryOn),
                             Instruction.Create(OpCodes.Ldstr, "Enemy.ManageAI no player_target_script"),
                             Instruction.Create(OpCodes.Call, CompatMethod(module, "Guards", "Hit")), Instruction.Create(OpCodes.Ret), carryOn);
        Count("guards Enemy.ManageAI", 1);

        // collider.transform.parent.GetComponentInChildren<T>() of a hit collider with no parent (Guards.InParent, which answers
        // null): Player.DetectTarget's two (the bot's look ahead, every frame it has no target; each null is skipped, as
        // `componentInChildren == null` continues) and Character.Punch's weapon touch (CheckWeaponTouched returns on null).
        TypeDefinition player = GameType(module, "Player"), character = GameType(module, "Character");
        if (player == null || character == null) return 0;
        TypeDefinition[] punches = character.NestedTypes.Where(t => t.Name.StartsWith("<Punch>c__Iterator")).ToArray();
        if (punches.Length != 1) throw new InvalidOperationException("Character.Punch: " + punches.Length + " coroutines, not 1");
        MethodDefinition detect = player.Methods.Single(m => m.Name == "DetectTarget" && m.Parameters.Count == 0);
        MethodDefinition punch = punches[0].Methods.Single(m => m.Name == "MoveNext");
        int guarded = GuardParentReads(module, detect, "Player.DetectTarget", null, 2) + GuardParentReads(module, punch, "Character.Punch", "Weapon", 1);

        // Character.Punch's char_script read: its enemy path tests `collider.transform.parent == null` first and continues,
        // but the gun path (a hit that isn't an enemy, by an enemy holding a gun) branches past that test, and a null
        // char_script there goes on to `char_script.HurtReal(...)` after a camera shake. The gun path's branch is sent to
        // the test instead, so a parentless hit continues on both paths, as the game does for an enemy.
        Instruction[] parentTests = punch.Body.Instructions.Where(i => Calls(i, "UnityEngine.Transform", "get_parent") &&
            i.Next.OpCode == OpCodes.Ldnull && Calls(i.Next.Next, "UnityEngine.Object", "op_Equality") &&
            (i.Next.Next.Next.OpCode == OpCodes.Brfalse || i.Next.Next.Next.OpCode == OpCodes.Brfalse_S)).ToArray();
        if (parentTests.Length != 1) throw new InvalidOperationException("Character.Punch: " + parentTests.Length + " transform.parent == null tests, not 1");
        Instruction test = parentTests[0].Previous.Previous.Previous, read = (Instruction)parentTests[0].Next.Next.Next.Operand;
        if (test.OpCode != OpCodes.Ldarg_0 || !Calls(test.Next.Next, "UnityEngine.Component", "get_transform") ||
            !read.Next.Next.Next.Next.Next.OpCode.Equals(OpCodes.Callvirt) || !(read.Next.Next.Next.Next.Next.Operand is GenericInstanceMethod) ||
            ((GenericInstanceMethod)read.Next.Next.Next.Next.Next.Operand).GenericArguments[0].Name != "Character")
            throw new InvalidOperationException("Character.Punch: the parent test isn't followed by the char_script read");
        Instruction[] past = punch.Body.Instructions.Where(i => i.Operand == read && i.Offset < test.Offset &&
                                                                (i.OpCode == OpCodes.Br || i.OpCode == OpCodes.Br_S)).ToArray();
        if (past.Length != 1) throw new InvalidOperationException("Character.Punch: " + past.Length + " branches past the parent test, not 1");
        past[0].Operand = test;
        Count("guards Character.Punch gun path through the parent test", 1);

        // A hit that IsEnemy accepts whose parent holds no Character (with friendly fire on IsEnemy accepts any object):
        // char_script is null, and `if (char_script != null) {...} else { ShakeAndVibrate(...); ...; char_script.HurtReal(...); }`
        // throws in the else. The shake stays; the HurtReal statement starts with
        //   if (char_script == null) { Guards.NoCharacter(collider, "Character.Punch"); goto <after HurtReal>; }
        // so the loop goes on to the next hit.
        Instruction store = read.Next.Next.Next.Next.Next.Next;
        var charScript = store.Operand as FieldReference;
        if (store.OpCode != OpCodes.Stfld || charScript == null)
            throw new InvalidOperationException("Character.Punch: the char_script read isn't stored in a field");
        Instruction nullTest = store.Next;  // ldarg.0; ldfld char_script; ldnull; op_Inequality; brfalse <else>
        if (nullTest.OpCode != OpCodes.Ldarg_0 || nullTest.Next.Operand != charScript || nullTest.Next.Next.OpCode != OpCodes.Ldnull ||
            !Calls(nullTest.Next.Next.Next, "UnityEngine.Object", "op_Inequality") ||
            (nullTest.Next.Next.Next.Next.OpCode != OpCodes.Brfalse && nullTest.Next.Next.Next.Next.OpCode != OpCodes.Brfalse_S))
            throw new InvalidOperationException("Character.Punch: no char_script != null test after the read");
        Instruction elseStart = (Instruction)nullTest.Next.Next.Next.Next.Operand, hurt = null;
        for (Instruction i = elseStart; i != null; i = i.Next)
            if (Calls(i, "Character", "HurtReal")) { hurt = i; break; }
        Instruction hurtStatement = null;
        for (Instruction i = elseStart; i != null && i != hurt; i = i.Next)
            if (i.OpCode == OpCodes.Ldarg_0 && i.Next.OpCode == OpCodes.Ldfld && i.Next.Operand == charScript) hurtStatement = i;
        bool shakes = false;
        for (Instruction i = elseStart; i != null && i != hurtStatement; i = i.Next) shakes |= Calls(i, "Character", "ShakeAndVibrate");
        if (hurt == null || hurtStatement == null || !shakes)
            throw new InvalidOperationException("Character.Punch: the else isn't ShakeAndVibrate ... char_script.HurtReal(...)");
        FieldReference hitCollider = ((Instruction)test.Next).Operand as FieldReference;  // the parent test's ldfld collider
        InsertBeforeRetarget(punch, hurtStatement,
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, charScript), Instruction.Create(OpCodes.Ldnull),
                             Instruction.Create(OpCodes.Call, (MethodReference)parentTests[0].Next.Next.Operand),  // UnityEngine.Object op_Equality
                             Instruction.Create(OpCodes.Brfalse, hurtStatement),
                             Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, hitCollider), Instruction.Create(OpCodes.Ldstr, "Character.Punch"),
                             Instruction.Create(OpCodes.Call, CompatMethod(module, "Guards", "NoCharacter")), Instruction.Create(OpCodes.Br, hurt.Next));
        Count("guards Character.Punch HurtReal on no Character", 1);

        // Level 8-5 BossWall.LateUpdate uses audio_source.pitch before Update() has fetched GameManager.GetMusicSource()
        // (docs/code.md: 2 guaranteed NREs at the start of Level 8-5). Fetch it lazily and return if still null.
        int extraGuards = 0;
        TypeDefinition bossWall = GameType(module, "BossWall");
        TypeDefinition gameManager = GameType(module, "GameManager");
        if (bossWall != null && gameManager != null)
        {
            MethodDefinition bwLate = MenuMethod(bossWall, "LateUpdate");
            FieldDefinition managePitch = bossWall.Fields.Single(f => f.Name == "manage_pitch_music");
            FieldDefinition audioSrc = bossWall.Fields.Single(f => f.Name == "audio_source");
            MethodDefinition getMusic = gameManager.Methods.Single(m => m.Name == "GetMusicSource" && m.IsStatic && m.Parameters.Count == 0);
            MethodReference objEq = (MethodReference)parentTests[0].Next.Next.Operand;  // UnityEngine.Object::op_Equality
            Instruction firstLate = bwLate.Body.Instructions[0];
            Instruction retLate = bwLate.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            Prepend(bwLate,
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, managePitch), Instruction.Create(OpCodes.Brfalse, firstLate),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, audioSrc), Instruction.Create(OpCodes.Ldnull),
                    Instruction.Create(OpCodes.Call, objEq), Instruction.Create(OpCodes.Brfalse, firstLate),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Call, getMusic), Instruction.Create(OpCodes.Stfld, audioSrc),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, audioSrc), Instruction.Create(OpCodes.Ldnull),
                    Instruction.Create(OpCodes.Call, objEq), Instruction.Create(OpCodes.Brtrue, retLate));
            Count("guards BossWall.LateUpdate audio_source", 1);
            extraGuards++;
        }

        // Survival 6 Mortar.Update throws NRE on ReturnToMenu when wait_before_fall_timer > 0 and target player p
        // (or p.ground_box) was destroyed by GameManager.ResetVariables (docs/code.md).
        TypeDefinition mortar = GameType(module, "Mortar");
        if (mortar != null)
        {
            MethodDefinition mUpd = MenuMethod(mortar, "Update");
            FieldDefinition waitTimer = mortar.Fields.Single(f => f.Name == "wait_before_fall_timer");
            FieldDefinition pField = mortar.Fields.Single(f => f.Name == "p");
            FieldDefinition groundBox = character.Fields.Single(f => f.Name == "ground_box");
            MethodReference objEq = (MethodReference)parentTests[0].Next.Next.Operand;  // UnityEngine.Object::op_Equality
            Instruction firstUpd = mUpd.Body.Instructions[0];
            Instruction retUpd = mUpd.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            Instruction clearTimer = Instruction.Create(OpCodes.Ldarg_0);
            Prepend(mUpd,
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, waitTimer),
                    Instruction.Create(OpCodes.Ldc_R4, 0f), Instruction.Create(OpCodes.Ble_Un, firstUpd),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, pField), Instruction.Create(OpCodes.Ldnull),
                    Instruction.Create(OpCodes.Call, objEq), Instruction.Create(OpCodes.Brtrue, clearTimer),
                    Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, pField), Instruction.Create(OpCodes.Ldfld, groundBox),
                    Instruction.Create(OpCodes.Ldnull), Instruction.Create(OpCodes.Call, objEq), Instruction.Create(OpCodes.Brfalse, firstUpd),
                    clearTimer, Instruction.Create(OpCodes.Ldc_R4, 0f), Instruction.Create(OpCodes.Stfld, waitTimer),
                    Instruction.Create(OpCodes.Br, retUpd));
            Count("guards Mortar.Update destroyed player", 1);
            extraGuards++;
        }

        return 2 + guarded + 2 + extraGuards;
    }

    // Each collider.transform.parent.GetComponentInChildren<T>() in a method (only T named only, if given) becomes
    // Guards.InParent<T>(collider.transform, site); there must be expected of them.
    static int GuardParentReads(ModuleDefinition module, MethodDefinition method, string site, string only, int expected)
    {
        MethodDefinition inParent = compat["MrbCompat.Guards"].Methods.Single(m => m.Name == "InParent");
        int n = 0;
        foreach (Instruction call in method.Body.Instructions.ToArray())
        {
            var generic = call.Operand as GenericInstanceMethod;
            if (generic == null || generic.Name != "GetComponentInChildren" || generic.Parameters.Count != 0 || generic.DeclaringType.FullName != "UnityEngine.Component" ||
                !Calls(call.Previous, "UnityEngine.Transform", "get_parent") || only != null && generic.GenericArguments[0].Name != only)
                continue;
            var guarded = new GenericInstanceMethod(module.ImportReference(inParent));
            guarded.GenericArguments.Add(generic.GenericArguments[0]);
            call.Previous.OpCode = OpCodes.Ldstr;  // in place: a branch to the get_parent call still lands here
            call.Previous.Operand = site;
            call.OpCode = OpCodes.Call;
            call.Operand = guarded;
            n++;
        }
        if (n != expected) throw new InvalidOperationException(site + ": " + n + " transform.parent.GetComponentInChildren" + (only == null ? "" : "<" + only + ">") + " calls, not " + expected);
        Count("guards " + site + " parentless hits", n);
        return n;
    }

    // ---- characters on demand ------------------------------------------------------------------------------

    // The four playable characters, loaded on first use (MrbCompat Characters, compat/Characters.cs; the asset side:
    // character_assets.py, which empties the scenes' GameManager.player_prefabs and player_spawn_prefabs). In
    // GameManager and its coroutines, each element read of the four arrays goes through Characters:
    // - player_prefabs[i] / player_spawn_prefabs[i] -> Prefab(array, i, spawn) (InitPlayers' first player), or
    //   Unloaded(array, i, spawn) where the entry is only stored or passed (ReAddPlayer; PlayerSelection.Init, whose
    //   prefab argument nothing uses);
    // - current_player_prefabs[i] / current_player_spawn_prefabs[i] -> Current(array, i, spawn), except where the game
    //   only tests the entry for null (SpawnNewPlayer: null means taken, and a marker isn't null);
    // - the static copy's two clones of the scene arrays go through CurrentArray (markers for "not loaded yet");
    // - GameManager.ResetPlayers (back to the menu) starts with Characters.Release, and GameManager.Update with
    //   Characters.Census(current_scene) (-mrb-char-census), and Menu.ValidatePlayer ends with Characters.Chosen()
    //   (-mrb-chars-early). Characters.TestBot (-mrb-chars-bot, -mrb-chars-cycle) runs from PerfLoad.Hold, at the
    //   start of GameManager.LoadLevel (HookLoadHold).
    static readonly string[] CharacterArrays = { "player_prefabs", "player_spawn_prefabs", "current_player_prefabs", "current_player_spawn_prefabs" };

    static int LoadCharactersOnDemand(ModuleDefinition module)
    {
        TypeDefinition manager = GameType(module, "GameManager");
        if (manager == null) return 0;
        var counts = new Dictionary<string, int> { { "Prefab", 0 }, { "Unloaded", 0 }, { "Current", 0 }, { "null test", 0 }, { "CurrentArray", 0 } };
        foreach (MethodDefinition method in AllTypes(new[] { manager }).SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray())
        {
            Dictionary<Instruction, Instruction[]> before = StackProducers(method);
            var edits = new List<KeyValuePair<Instruction, string>>();
            foreach (Instruction load in method.Body.Instructions)
            {
                var field = load.Operand as FieldReference;
                if (field != null && (load.OpCode == OpCodes.Ldfld || load.OpCode == OpCodes.Ldsfld) && CharacterArrays.Contains(field.Name) &&
                    field.DeclaringType.FullName == "GameManager" && load.Next != null && Calls(load.Next, "System.Array", "Clone"))
                    edits.Add(new KeyValuePair<Instruction, string>(load.Next, "CurrentArray" + (field.Name.Contains("spawn") ? " spawn" : "")));
            }
            foreach (Instruction element in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldelem_Ref))
            {
                Instruction[] stack;
                if (!before.TryGetValue(element, out stack) || stack.Length < 2 || stack[stack.Length - 2] == null) continue;
                var field = stack[stack.Length - 2].Operand as FieldReference;
                if (field == null || !CharacterArrays.Contains(field.Name) || field.DeclaringType.FullName != "GameManager") continue;
                string rule;
                if (field.Name.StartsWith("current_"))
                {
                    Instruction next = element.Next;
                    bool nullTest = next.OpCode == OpCodes.Brtrue || next.OpCode == OpCodes.Brfalse || next.OpCode == OpCodes.Brtrue_S ||
                                    next.OpCode == OpCodes.Brfalse_S || Calls(next, "UnityEngine.Object", "op_Implicit") ||
                                    (next.OpCode == OpCodes.Ldnull && (Calls(next.Next, "UnityEngine.Object", "op_Equality") ||
                                                                       Calls(next.Next, "UnityEngine.Object", "op_Inequality")));
                    rule = nullTest ? "null test" : "Current";
                }
                else rule = method.Name == "ReAddPlayer" || Calls(element.Next, "PlayerSelection", "Init") ? "Unloaded" : "Prefab";
                edits.Add(new KeyValuePair<Instruction, string>(element, rule + (field.Name.Contains("spawn") ? " spawn" : "")));
            }
            foreach (KeyValuePair<Instruction, string> edit in edits)
            {
                bool spawn = edit.Value.EndsWith(" spawn");
                string rule = spawn ? edit.Value.Substring(0, edit.Value.Length - " spawn".Length) : edit.Value;
                counts[rule]++;
                if (rule == "null test") continue;
                ILProcessor il = method.Body.GetILProcessor();
                if (rule == "CurrentArray")
                {
                    InsertAfter(il, edit.Key, Instruction.Create(spawn ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
                                Instruction.Create(OpCodes.Call, CompatMethod(module, "Characters", "CurrentArray")));
                    continue;
                }
                // The array and the index are on the stack: Characters.<rule>(array, index, spawn) replaces ldelem.ref.
                InsertBefore(il, edit.Key, Instruction.Create(spawn ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                edit.Key.OpCode = OpCodes.Call;
                edit.Key.Operand = CompatMethod(module, "Characters", rule);
            }
        }
        foreach (KeyValuePair<string, int> count in counts) Count("characters " + count.Key, count.Value);
        var expected = new Dictionary<string, int> { { "Prefab", 4 }, { "Unloaded", 3 }, { "Current", 3 }, { "null test", 1 }, { "CurrentArray", 2 } };
        if (expected.Any(e => counts[e.Key] != e.Value))
            throw new InvalidOperationException("GameManager's character array reads changed: " +
                                                string.Join(", ", counts.Select(c => c.Key + " " + c.Value).ToArray()));

        Prepend(manager.Methods.Single(m => m.Name == "ResetPlayers" && m.IsStatic), Instruction.Create(OpCodes.Call, CompatMethod(module, "Characters", "Release")));
        FieldDefinition scene = manager.Fields.Single(f => f.Name == "current_scene" && f.IsStatic);
        Prepend(manager.Methods.Single(m => m.Name == "Update" && m.Parameters.Count == 0),
                Instruction.Create(OpCodes.Ldsfld, scene), Instruction.Create(OpCodes.Call, CompatMethod(module, "Characters", "Census")));
        // Menu.ValidatePlayer(player), where a player or a bot confirms a fighter (PlayerPrefs Player<n>), ends with
        // Characters.Chosen() (the early preload, -mrb-chars-early).
        TypeDefinition menu = GameType(module, "Menu");
        int chosen = menu == null ? 0 : BeforeRets(menu.Methods.Single(m => m.Name == "ValidatePlayer" && HasParameters(m, "System.Int32")),
                                                   () => new[] { Instruction.Create(OpCodes.Call, CompatMethod(module, "Characters", "Chosen")) });
        Count("characters Menu.ValidatePlayer", chosen);
        return counts.Values.Sum() + 2 + chosen;
    }

    // ---- touch --------------------------------------------------------------------------------------------

    // Life and Berserk on the PS Vita are the front touchscreen's halves (MrbCompat TouchZones; the PS Vita
    // has no L2 and R2). The game reads the two actions only in Player.UpdateHuman, as
    // rewired_player.GetButton("Life"), GetButtonDown("Life") and the same for "Berserk" (no GetButtonUp, no
    // read by action id, no read with a computed name: the rewriter finds every Rewired.Player.GetButton*
    // call with one of the two names, wherever it is). After each, the value goes through
    // TouchZones.Held/Down/Up(value, this, rewired_player.id, action), which or-s in the zone for Rewired's
    // Player1 (runtime id 0, read from Rewired) on the PS Vita. Hooking the reads, rather than a Rewired custom
    // controller, needs no change to the Input Manager's data (a custom controller, its maps and an assignment to Player1) and touches nothing else the
    // game reads through Rewired (the menus' navigation, the keyboard remapping screens).
    static readonly Dictionary<string, string> TouchReads = new Dictionary<string, string>
    {
        { "GetButton", "Held" }, { "GetButtonDown", "Down" }, { "GetButtonUp", "Up" },
    };

    static int PatchTouchZones(ModuleDefinition module)
    {
        // The four reads the game has must all be found (NO MATCH otherwise).
        foreach (string action in new[] { "Life", "Berserk" })
            foreach (string read in new[] { "GetButton", "GetButtonDown" }) Count("touch " + read + "(\"" + action + "\")", 0);
        int count = 0;
        foreach (MethodDefinition method in Bodies(module).ToArray())
            foreach (Instruction call in method.Body.Instructions.ToArray())
            {
                var called = call.Operand as MethodReference;
                string rule;
                if (called == null || called.DeclaringType.FullName != "Rewired.Player" || !TouchReads.TryGetValue(called.Name, out rule) ||
                    !HasParameters(called, "System.String"))
                    continue;
                Instruction name = call.Previous;
                var action = name.Operand as string;
                if (name.OpCode != OpCodes.Ldstr || (action != "Life" && action != "Berserk")) continue;
                // The receiver: this.<field of type Rewired.Player>, loaded again for its id; this goes too (DiagTouch).
                Instruction load = name.Previous, self = load == null ? null : load.Previous;
                var field = load == null ? null : load.Operand as FieldReference;
                if (load == null || self == null || load.OpCode != OpCodes.Ldfld || field == null || field.FieldType.FullName != "Rewired.Player" || self.OpCode != OpCodes.Ldarg_0 || method.IsStatic)
                {
                    Problem(module, "Rewired read of " + action + " with a receiver PatchTouchZones doesn't know, in " + method.FullName);
                    continue;
                }
                var id = new MethodReference("get_id", module.TypeSystem.Int32, called.DeclaringType) { HasThis = true };
                InsertAfter(method.Body.GetILProcessor(), call, Instruction.Create(OpCodes.Ldarg_0),
                            Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldfld, field), Instruction.Create(OpCodes.Callvirt, id),
                            Instruction.Create(OpCodes.Ldstr, action), Instruction.Create(OpCodes.Call, CompatMethod(module, "TouchZones", rule)));
                Count("touch " + called.Name + "(\"" + action + "\")", 1);
                count++;
            }
        return count;
    }

    // ---- native -------------------------------------------------------------------------------------------

    // Nothing written may still reach a library the PS Vita lacks: no reference to XInputDotNetPure (whose
    // two P/Invokes call XInputInterface; nothing in the game calls it), Rewired_Windows_Lib (Rewired loads
    // it by name on Windows only), SonyNP or SonyPS4CommonDialog (the PS4 release's; nothing references
    // them), and no P/Invoke left to Steam's libraries, XInput or kernel32. Rewired_Core's own P/Invokes
    // (SDL2, for Linux and macOS) stay: Rewired calls them on those platforms only. Returns the assemblies
    // checked.
    static readonly string[] AbsentAssemblies = { "XInputDotNetPure", "Rewired_Windows_Lib", "SonyNP", "SonyPS4CommonDialog" };
    static readonly string[] AbsentLibraries = { "csteamworks", "steam_api", "steam_api64", "sdkencryptedappticket", "xinputinterface", "kernel32" };

    static int CheckNativeLibraries(ModuleDefinition module)
    {
        foreach (AssemblyNameReference reference in module.AssemblyReferences)
            if (AbsentAssemblies.Contains(reference.Name)) Problem(module, "references " + reference.Name + ", which the PS Vita build leaves out");
        foreach (MethodDefinition method in AllTypes(module.Types).SelectMany(t => t.Methods).Where(m => m.IsPInvokeImpl))
        {
            string library = method.PInvokeInfo.Module.Name.ToLowerInvariant();
            if (library.EndsWith(".dll")) library = library.Substring(0, library.Length - 4);
            if (AbsentLibraries.Contains(library)) Problem(module, "P/Invoke to " + method.PInvokeInfo.Module.Name + " left: " + method.FullName);
        }
        return 1;
    }
}
