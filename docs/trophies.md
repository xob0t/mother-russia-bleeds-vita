# PS Vita Trophies

Mother Russia Bleeds on PS Vita ships a local PS Vita trophy set (`MRBV00001_00`, `large` policy: 1 Platinum + 33 trophies, 1,020 points) powered by `vita-port-kit`'s trophy packer (`vitakit.trophies`), native plugin (`MrbTrophy.suprx`), and managed runtime (`kit:compat/Trophies.cs` + `kit:compat/PowerWatch.cs`).

## Requirements on PS Vita

- **PS Vita on retail firmware (HENkaku / Ensō)**: install the [NoTrpDrm](https://github.com/Rinnegatamante/NoTrpDrm) taiHEN plugin under `*main` in `ur0:tai/config.txt` and reboot.
  - NoTrpDrm disables the firmware's NP communication-signature check and `TROPHY.TRP` signature check so unsigned homebrew trophy packs work.
  - **NoNpDrm is not a substitute** — it does not patch trophy signature checks.
  - Without NoTrpDrm, trophy setup fails with `0x8055160b`, `0x8055160c`, or `0x80551617`; `MrbCompat.Trophies` logs one `MRB_TROPHY disabled: ...` line and disables trophies for the session so gameplay is unaffected.
- **Vita3K**: accepts unsigned trophy packs directly with no plugin required.
- **Local-only / PSN caution**: homebrew trophy sets are not registered on Sony's servers. Treat them as local-only and do not sync a console containing homebrew trophy databases with a live PlayStation Network account.

## What is mapped

All 33 Steam achievements for app `361300` (whose Steam API names `TRUE_WARRIOR`..`DONT_PLAY_WITH_KNIVES` match `GameAchievements.AchievementType` 1:1) are fetched at build time into `work/trophies/cache/` and paired with the Platinum trophy (`id = 0`, *Mother Russia Bleeds Platinum*, unlocked automatically by the PS Vita firmware when trophies `1..33` are unlocked).

- **`port.toml [trophies]`** sets `policy = "large"` and `[trophies.platinum]`. Trophy grades are fitted deterministically from Steam's global unlock percentages by `vitakit.trophies.fit_grades` into Sony's `large` point budget (950–1,050 points; 5 Gold + 10 Silver + 18 Bronze = 1,020 points).
- **`trophies.lock`** locks the key→ID order (`TRUE_WARRIOR` = `1` through `DONT_PLAY_WITH_KNIVES` = `33`).
- Achievement names, descriptions, hidden flags, global unlock percentages, and icons are fetched from Steam on the user's machine at build time and are not committed or redistributed by this repository.

**Keep IDs stable once shipped:** the PS Vita trophy database indexes unlocks by integer `id` (`0..127`), not by key.

### Icons

No trophy PNGs are committed in this repository; resolved icons are written into `work/trophies/resolved/` at build time:

- **Trophies `1..33` (`TROP001.PNG`..`TROP033.PNG`, 240×240 RGBA)**: fetched from Steam's public achievement icon CDN and resized with Lanczos resampling.
- **Set banner (`ICON0.PNG`, 320×176 RGBA)**: composed from the game's LiveArea/store art (`work/livearea/`) fetched at build time.
- **Platinum (`TROP000.PNG`, 240×240 RGBA) and offline fallbacks**: drawn deterministically at build time by `vitakit.trophy_icons`. Offline builds with no cache fall back to generated placeholders and `port.toml`/`trophies.lock` text with a clear log line instead of failing.

## How it is wired

1. **Rewriter pass (`RouteAchievements` in `tools/downgrade/rewriter/Passes.cs`, registered in `tools/downgrade/DowngradeAssemblies.cs`)**:
   - Hooks `Toolbox.SetAchievement(GameAchievements.AchievementType, bool)` → `MrbCompat.TrophySync.Unlock(object)` → `MrbCompat.Trophies.Unlock(string)` for live gameplay unlocks (both Steam and GOG source builds).
   - Hooks `Toolbox.CheckAchievements(Dictionary<GameAchievements.AchievementType, bool>)` (called by `Toolbox.LoadData`) → `MrbCompat.TrophySync.SyncDict(object)` so previously unlocked achievements in `Savegame.nekro` sync cleanly into the PS Vita trophy database on boot without re-toasting already-unlocked trophies.
   - On Windows builds, `MrbCompat.Trophies.Unlock` is a no-op.
2. **Compat library (`MrbCompat.dll`)**:
   - Compiles `kit:compat/Trophies.cs` alongside `kit:compat/PowerWatch.cs` (rendered with `Mrb` names from `port.toml [assets]`) and `compat/TrophySync.cs`.
   - `Diag.PortModules()` (`tools/downgrade/compat/Diag.cs`) runs `Guard("Trophies", Trophies.Install)` after `PowerWatch` and `Clock`.
   - Passing `-mrb-trophies off` in `ux0:data/mrb/args.txt` disables trophy initialization and unlocks for a test run.
3. **Build outputs**:
   - `sce_sys/trophy/MRBV00001_00/TROPHY.TRP` — v2 unencrypted trophy pack.
   - `Media/Plugins/trophies.tsv` — runtime key-to-ID map (`np_comm_id\tMRBV00001_00`, then `<id>\t<key>`).
   - `Media/Plugins/MrbTrophy.suprx` and `MrbTrophy.suprx.b.suprx` — native PRX wrapping `SceNpTrophy` and `SceNpTrophySetupDialog`.
   - `PlayerSettings.PSVita` (`DowngradeBuild.cs`) sets `MRBV00001_00` and the trophy pack path in the built player. `NP_COMMUNICATION_ID` is intentionally omitted from `sce_sys/param.sfo`.

## Testing

### Local checks (no console)

```powershell
# Populate Steam cache (work/trophies/cache/), build TROPHY.TRP + trophies.tsv, and verify (including psp2pubcmd)
uv run python -m vitakit.trophies fetch
uv run python -m vitakit.trophies build
uv run python -m vitakit.trophies verify work/trophies/TROPHY.TRP

# Full PS Vita build (runs fetch+build automatically, bakes npCommunicationsID into eboot.bin, builds MrbTrophy.suprx)
$env:MRB_GFX_JOBS='off'
uv run python tools/downgrade/pipeline.py --platform vita build
```

### PS Vita and Vita3K verification checklist

1. **Setup dialog**: launch the updated build; confirm `MRB_TROPHY setup started (MRBV00001_00, 33 mapped)` followed by `MRB_TROPHY ready (MRBV00001_00, <N> already unlocked)` in `log.txt`, and confirm **Mother Russia Bleeds** appears in the Trophies app with 34 entries.
2. **Unlock toast**: unlock an achievement in gameplay (or restore from an existing `Savegame.nekro`); confirm the PS Vita trophy notification toast appears and `MRB_TROPHY unlocked #<NNN> (<KEY>)` is logged.
3. **Without NoTrpDrm (retail PS Vita only)**: launch without NoTrpDrm; confirm setup fails gracefully with `0x8055160b`, `0x8055160c`, or `0x80551617`, logs one `MRB_TROPHY disabled: ...` line, and gameplay continues normally.
4. **Opt-out flag**: launch with `-mrb-trophies off` in `ux0:data/mrb/args.txt` and confirm `MRB_TROPHY disabled: -mrb-trophies off` is logged.
