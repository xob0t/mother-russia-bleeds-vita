using System;
using System.Collections.Generic;
using Mono.Cecil;

// Mother Russia Bleeds' part of DowngradeAssemblies (with kit:DowngradeAssemblies.cs, Redirect.cs, Runtime.cs,
// Patches.cs, Stack.cs): tables, pre-retarget MovieTexture rewrite, and all passes in order.
partial class DowngradeAssemblies
{
    static partial void PortTables()
    {
        // Unity 5.3's assemblies: none of the newer engines' renamed types and attributes.
        renamedTypes.Clear();
        renamedNestedTypes.Clear();
        strippedAttributes.Clear();
        // MRB opens Savegame.nekro directly (RouteSaveFiles) and does not call DateTime.Now or persistentDataPath.
        OptionalRules.Add("DateTime.Now");
        OptionalRules.Add("persistentDataPath");
        // Vita-only passes that emit references to UnityEngine.PSVitaModule skip cleanly on Windows builds.
        QuietOptionalPasses.Add("AddFmvTransfer");
        QuietOptionalPasses.Add("AddVitaMemoryReaders");
        // Optional measurement passes controlled by env vars.
        QuietOptionalPasses.Add("ProfileCrowdCalls");
        QuietOptionalPasses.Add("TraceGameCalls");
    }

    // Retype UnityEngine.MovieTexture -> UnityEngine.Texture and route its calls to MrbCompat.Movies BEFORE
    // Rewrite() retargets missing types to ApiShimsUnity5 (SplashScreen reads audioClip and duration as well).
    static partial void PortBeforeRetarget(ModuleDefinition module, ref string prefix, ref string suffix)
    {
        if (module.Assembly.Name.Name != "MRB.Game") return;
        int sites = ReplaceMovieTexture(module);
        Count("pass ReplaceMovieTexture", sites);
        suffix += " movieTexture=" + sites;
    }

    static partial void PortPasses(List<Pass> passes)
    {
        passes.Add(new Pass("redirect", Scope.All, RedirectMembers));
        // Rewired (PatchRewiredPlatform from kit:rewriter/Patches.cs)
        passes.Add(new Pass("rewired", Scope.Game, PatchRewiredPlatform));
        passes.Add(new Pass("rewired", Scope.All, SkipEmptyJoystickAxes));
        passes.Add(new Pass("rewired", Scope.All, SkipUnityMouse));
        // Steam, saves, platform, guards, characters, prompts, touch, menus
        passes.Add(new Pass("steam", Scope.Game, StubSteamworks));
        passes.Add(new Pass("steam", Scope.Game, GateSteamLibrary));
        passes.Add(new Pass("trophies", Scope.Game, RouteAchievements));
        passes.Add(new Pass("saves", Scope.Game, RouteSaveFiles));
        passes.Add(new Pass("platform", Scope.Game, PatchFlashCapture));
        passes.Add(new Pass("guards", Scope.Game, GuardGameNulls));
        passes.Add(new Pass("characters", Scope.Game, LoadCharactersOnDemand));
        passes.Add(new Pass("prompts", Scope.Game, PatchPromptCategory));
        passes.Add(new Pass("prompts", Scope.Game, PatchPromptNames));
        passes.Add(new Pass("touch", Scope.Game, PatchTouchZones));
        passes.Add(new Pass("menus", Scope.Game, PatchMenus));
        // Vita FMV heap transfer (UnityEngine.PSVitaModule on Vita; skipped on Windows)
        passes.Add(new Pass("memory", Scope.Game, AddFmvTransfer));
        // Performance passes (docs/perf.md, docs/gpu.md, docs/loading.md, docs/physics.md, docs/script.md)
        passes.Add(new Pass("perf", Scope.Game, HookGcPoints));
        passes.Add(new Pass("perf", Scope.Game, HookParticleCheck));
        passes.Add(new Pass("perf", Scope.Game, HookDecorCheck));
        passes.Add(new Pass("perf", Scope.All, SkipRewiredFrame));
        passes.Add(new Pass("perf", Scope.Game, AnswerRewiredDirect));
        passes.Add(new Pass("perf", Scope.Game, HookEngineLookups));
        passes.Add(new Pass("perf", Scope.Game, HookMenuAnimators));
        passes.Add(new Pass("perf", Scope.Game, HookUiAnimators));
        passes.Add(new Pass("perf", Scope.Game, HookDialogUi));
        passes.Add(new Pass("perf", Scope.Game, HookAchievementPages));
        passes.Add(new Pass("perf", Scope.All, HookSpawns));
        passes.Add(new Pass("perf", Scope.Game, HookCorpseRest));
        passes.Add(new Pass("gpu", Scope.Game, HookPerfGpuInstall));
        passes.Add(new Pass("gpu", Scope.Game, HookHealPulse));
        passes.Add(new Pass("gpu", Scope.Game, PinLensBlurPass));
        passes.Add(new Pass("gpu", Scope.Game, HookWorldToScreenPoint));
        passes.Add(new Pass("gpu", Scope.Game, FixGlitchTempRt));
        passes.Add(new Pass("perf", Scope.All, HookLoad));
        passes.Add(new Pass("physics", Scope.Game, HookPerfPhysicsInstall));
        passes.Add(new Pass("physics", Scope.Game, HookCharacterFixedUpdate));
        passes.Add(new Pass("physics", Scope.Game, HookCharacterLateUpdate));
        passes.Add(new Pass("physics", Scope.Game, HookEnemyUpdate));
        passes.Add(new Pass("physics", Scope.Game, ScaleStepDelta));
        passes.Add(new Pass("script", Scope.Game, HookPerfScriptInstall));
        passes.Add(new Pass("script", Scope.Game, HookOffscreenDecor));
        passes.Add(new Pass("crowd", Scope.Game, HookPerfCrowdInstall));
        passes.Add(new Pass("crowd", Scope.Game, HookCharacterHotPaths));
        passes.Add(new Pass("crowd", Scope.Game, HookAnimatorNames));
        passes.Add(new Pass("crowd", Scope.Game, HookWeaponRest));
        passes.Add(new Pass("crowd", Scope.Game, HookSameTransformWrites));
        passes.Add(new Pass("crowd", Scope.Game, HookSecurityCasts));
        passes.Add(new Pass("crowd", Scope.Game, HookWallCasts));
        passes.Add(new Pass("crowd", Scope.Game, HookEnemyCount));
        passes.Add(new Pass("crowd", Scope.Game, HookEnemyTargets));
        passes.Add(new Pass("crowd", Scope.Game, HookShadows));
        passes.Add(new Pass("crowd", Scope.Game, HookAudioCrowd));
        passes.Add(new Pass("crowd", Scope.Game, ProfileCrowdCalls, "MRB_CROWD_PROFILE"));
        // Diagnostics & harness (TimeUpdateRoots / TraceGameCalls outermost)
        passes.Add(new Pass("diag", Scope.Game, HookDiagInstall));
        passes.Add(new Pass("diag", Scope.Game, HookLevelEvents));
        passes.Add(new Pass("perf", Scope.Game, HookLoadHold));
        passes.Add(new Pass("diag", Scope.Game, PatchAutoplayLead));
        passes.Add(new Pass("diag", Scope.Game, AddVitaMemoryReaders));
        passes.Add(new Pass("diag", Scope.All, TimeUpdateRoots));
        passes.Add(new Pass("diag", Scope.Game, TraceGameCalls, "MRB_EXC_TRACE"));
        // Final sanity check: no forbidden PC/PS4 native libraries left
        passes.Add(new Pass("native", Scope.All, CheckNativeLibraries));
    }

    static partial void PortCursorCalls(List<string> calls)
    {
        calls.Add("set_lockState");
    }
}
