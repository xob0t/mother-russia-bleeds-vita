# Levels in Vita3K

What each scene does on the port in Vita3K on green, from the diag harness's sweeps (docs/diag.md).
The integrator keeps it; the evidence (logs, screenshots, issues) is in `work/sweep/`, the issue list in `work/sweep/issues.md`.
Prose here is one sentence per line.

## How it was measured

- `-mrb-sweep 60 -mrb-autoplay -mrb-god -mrb-heartbeat 10`, scenes 1-22 on instance 31 and 23-45 on instance 34, with a screenshot of the emulator every 15 s (`/opt/vita3k/mrb/sweepmon.sh` on green, which also names each shot by the scene the log reports).
- Pass 1: build of 13:58 (before the quality rule, the Distortion fix, the prompt art and the flash fix).
- Pass 2: build of 15:32 (`14c9a905…`), with all of those.
- Pass 3: build of 16:56 (`0bfdcab8…`): plus the camera clear rule, the shader agent's cmp fix and the autoplay fixes.
- Pass 4: build of 19:17 (`976055fd…`): plus IL2CPP null and bounds checks.
- Pass 5: build of 20:29 (`08509f1e…`): plus the Rewired keyboard fix, the null guards and the lighting agent's Vita SubShaders.
- Pass 6: build 13 (21:45, `6ac0ff67…`): scenes 23-45 all ok; scenes 1-22 stopped in Level 1-1 on a one-off Vita3K host crash (scenes 1-6 ran clean on build 18).
- Pass 7: build 19 (23:13, `b0b25509…`): plus dynamic batching, characters on demand and `-mrb-light-baked off`. All 45 ok; 2 NREs (Level 8-5); free main memory 45 MB higher than pass 5 on average (lowest 197.5 MB, Level 2-2).
- Targeted runs: bosses (1-3, 2-3, 3-4, 7-3, 8-5, Survival 4) at 180 s, autoplay rechecks (5-2, 3-3, 8-6) at 240 s, and 5-5 with the scene dump (`work/sweep/mrb-b5b-*`, `mrb-d55-*`).
- green was shared with other sessions at load 30-100 on 12 cores, so load times and frame rates are the emulator's under load: they say nothing about the console. Free memory (`PSVita.Diagnostics`) is the player's own figure and does compare.
- Load s: `MRB_LOAD` (GameManager.LoadLevel to the scene's InitAwake). free_main is the lowest heartbeat or sweep value in the scene, in MB; free_cdram likewise.

## Summary

- Every one of the 45 playable scenes loads and plays in all seven passes; no emulator crash (`|C|`), no `PC is 0x0`, no load timeout.
- Since pass 3 every scene draws (Level 4-4 and 7-2 were black before the camera clear rule). Open visual problems: Level 5-5's boss phase is black except the HUD (spot-lit, issue S2), and large background textures intermittently vanish late in a long sweep: Level 8-4's top-left room tile (passes 1-3), Survival 2's whole background (pass 4) (G2).
- Memory: free main memory stays at 149-213 MB in every scene with no downward trend over a 45-scene sweep (no leak). CDRAM is full in every level (free_cdram 0.0), so textures spill into main memory, as docs/memory.md predicts. The managed heap in use is 19-28 MB.
- Lowest free main memory: Survival 4 (149), Level 4-3 (150-152), Level 6-1 (151): the scenes docs/memory.md lists as heaviest.
- Logs: no "Shader Unsupported" from the player, no missing assets. "Icon missing" warnings (hundreds per run in pass 1) are gone from pass 2 on. "Sound missing : Break …" comes from the shipped game.
- Null accesses: before the IL2CPP null checks Vita3K logged 500-900 page-0 reads per half sweep (each a data abort on the console); with them (pass 4) none, and the sites throw NullReferenceException instead: Survival 5 (123), Level 0-1 (10), Level 2-2 (6), Level 8-5 (2), plus the caught Rewired trim at startup. The code agent's null guards (build 9 on) cover the hottest ones: pass 5 has 4 NREs in all (Level 8-5 twice in play, Level 8-4 and Survival 6 on the way back to the menu).

## Lighting before and after `-mrb-light-baked off` (build 19)

- Before (builds up to 13): Level 5-5's boss phase was black except the HUD; Level 2-1's cell, 5-2's club and other spot- or point-lit rooms had no light pools, because the Mixed lights counted as baked with no lightmaps.
- After (build 19): the 5-5 boss room shows its spot pools as in the PC game (`work/diagpc/mrb/mrb-shots/t0090-Level_5-5.png`), and the bot beat the Butcher; 5-2's neon floor pools match the PC reference (`work/diagpc2/mrb/mrb-shots/t0040-Level_5-2.png`); 2-1's window throws its light; 4-2, 6-3 and 1-3 have local pools. Nothing doubled or over-bright. Sheets: `work/sweep/b19-55.png`, `work/sweep/b19-lit.png`.
- Characters on demand (build 19): free_main in Level 4-3 rose from 169 MB (build 18) to 212 MB.

## Scenes (pass 1 against pass 7)

| # | Scene | Load s (p1 / p7) | Result | free_main MB, min (p1 / p7) | free_cdram min | used_heap max | Emu fps (p7) | Notes |
|--:|---|--:|---|--:|--:|--:|--:|---|
| 1 | Tutorial | 6.7 / 1.8 | ok (reached Level 0-1) | 183 / 233 | 1.7 | 21.3 | 34.5 | Tutorial boards show Vita glyphs (pass 2 on). |
| 2 | Level 0-1 | 7.4 / 1.4 | ok | 190 / 226 | 12.6 | 22.1 | 32.6 | 10 NREs in pass 4 (before the null guards); none in pass 5. |
| 3 | Level 1-Intro | 0.8 / 0.4 | ok (reached Level 1-1) | 178 / 212 | 0.8 | 21.2 | 38.6 | Cutscene; skipped to 1-1. |
| 4 | Level 1-1 | 12.3 / 1.4 | ok | 178 / 212 | 0.5 | 22.7 | 38.7 |  |
| 5 | Level 1-2 | 13.6 / 1.4 | ok | 175 / 204 | 0.1 | 23.9 | 24.4 |  |
| 6 | Level 1-3 | 8.6 / 1.6 | ok | 180 / 226 | 3.6 | 23.4 | 20.2 |  |
| 7 | Level 2-1 | 4.3 / 2.0 | ok | 164 / 213 | 0.0 | 22.6 | 12.6 | Nearly black start ("YOUR TURN, LITTLE MAN"): authored (World Light 2 turns on when DoorWall breaks). |
| 8 | Level 2-2 | 5.2 / 1.5 | ok | 153 / 198 | 0.1 | 26.1 | 4.3 | 6 NREs in pass 4; none in pass 5. |
| 9 | Level 2-3 | 3.9 / 2.7 | ok | 179 / 221 | 4.1 | 24.4 | 6.0 |  |
| 10 | Level 3-1 | 4.4 / 3.9 | ok | 161 / 206 | 0.1 | 24.3 | 5.9 |  |
| 11 | Level 3-2 | 2.4 / 2.8 | ok | 179 / 222 | 12.4 | 24.1 | 7.3 |  |
| 12 | Level 3-3 | 3.6 / 1.9 | ok | 168 / 221 | 1.9 | 24.2 | 5.7 | Autoplay stalled until build 5 (D1). |
| 13 | Level 3-4 | 5.1 / 1.7 | ok | 163 / 219 | 0.1 | 24.4 | 24.5 |  |
| 14 | Level 4-1 | 10.2 / 2.1 | ok | 191 / 221 | 25.7 | 25.6 | 9.2 |  |
| 15 | Level 4-2 | 15.5 / 2.6 | ok | 163 / 218 | 0.1 | 25.1 | 11.4 |  |
| 16 | Level 4-3 | 6.7 / 2.0 | ok | 150 / 205 | 0.0 | 24.9 | 15.7 |  |
| 17 | Level 4-4 | 3.4 / 1.5 | ok | 175 / 220 | 11.0 | 25.1 | 12.2 | Black, HUD included, until build 5 (camera clears nothing, P3); renders since. Boss reached in 180 s runs. |
| 18 | Level 5-1 | 7.6 / 1.5 | ok | 199 / 220 | 35.3 | 24.7 | 10.2 |  |
| 19 | Level 5-2 | 6.2 / 2.2 | ok | 164 / 220 | 0.1 | 23.9 | 3.2 | Autoplay stalled until build 5 (D1); now moves but 2-6 emu fps. |
| 20 | Level 5-3 | 6.8 / 3.5 | ok | 172 / 213 | 5.1 | 24.9 | 8.1 | Bot finished it; reached 5-4. |
| 21 | Level 5-4 | 3.7 / 3.3 | ok | 171 / 220 | 7.2 | 25.7 | 6.2 |  |
| 22 | Level 5-5 | 4.8 / 6.2 | ok | 174 / 220 | 9.7 | 25.9 | 7.2 | Boss (Butcher). Boss phase black except the HUD until build 19 (S2); lit like the PC since. |
| 23 | Level 6-1 | 8.2 / 2.2 | ok | 151 / 212 | 0.0 | 21.9 | 21.9 | Pass 1: black squares in the rain (S1, fixed). |
| 24 | Level 6-2 | 8.5 / 1.8 | ok | 157 / 203 | 0.0 | 23.2 | 14.3 | Pass 1: black squares in the rain (S1, fixed). |
| 25 | Level 6-3 | 13.9 / 1.3 | ok | 183 / 221 | 1.6 | 23.2 | 12.0 | Boss (tyrant/tank). Yellow flame jet is the game's own colour. |
| 26 | Level 7-1 | 11.2 / 1.4 | ok | 183 / 222 | 9.4 | 23.2 | 36.2 | Bright blue parking: two world lights + light-beam layer; same in both passes. Check against PC on the console. |
| 27 | Level 7-2 | 8.1 / 1.2 | ok (reached Level 7-3) | 166 / 212 | 0.4 | 23.0 | 5.7 | Black until build 5 (camera clears nothing, P3); renders since. Short; reaches 7-3. |
| 28 | Level 7-3 | 6.1 / 2.5 | ok | 165 / 210 | 0.4 | 22.2 | 2.3 | Arena boss. Dark red, matches the game's level-select art. |
| 29 | Level 7-4 | 1.6 / 0.9 | ok (reached Level 8-1) | 168 / 204 | 0.0 | 22.5 | 15.5 | Cutscene; reaches 8-1. |
| 30 | Level 8-1 | 5.1 / 1.6 | ok | 167 / 203 | 0.0 | 23.2 | 10.6 |  |
| 31 | Level 8-2 | 4.2 / 3.3 | ok | 170 / 218 | 0.0 | 24.9 | 9.4 |  |
| 32 | Level 8-3 | 3.5 / 3.7 | ok | 174 / 221 | 8.8 | 24.2 | 6.2 |  |
| 33 | Level 8-4 | 3.1 / 3.1 | ok | 159 / 213 | 0.0 | 24.8 | 15.8 | Passes 1-3: city Panorama in place of the top-left room tile after 10 scenes (G2, intermittent; not in pass 4). |
| 34 | Level 8-5 | 4.5 / 2.1 | ok | 169 / 214 | 0.1 | 24.1 | 2.2 | Nekro boss; 1-2 NREs 7-21 s in, every pass (C4). |
| 35 | Level 8-6 | 1.8 / 0.9 | ok (reached Menu) | 181 / 215 | 18.1 | 25.0 | 26.4 | Ending cutscene; reaches the menu since build 5. |
| 36 | Survival 0 | 12.3 / 2.3 | ok | 185 / 220 | 19.3 | 24.6 | 11.3 |  |
| 37 | Survival 1 | 15.0 / 2.8 | ok | 169 / 218 | 4.0 | 24.1 | 15.8 |  |
| 38 | Survival 2 | 5.9 / 2.3 | ok | 171 / 219 | 6.9 | 23.9 | 9.1 | Pass 4: the background vanished 16 s in (G2, intermittent texture loss). |
| 39 | Survival 3 | 4.3 / 1.5 | ok | 183 / 219 | 19.3 | 24.1 | 5.3 |  |
| 40 | Survival 4 | 9.3 / 2.2 | ok | 149 / 203 | 0.0 | 24.2 | 12.3 |  |
| 41 | Survival 5 | 6.3 / 2.0 | ok | 170 / 217 | 6.5 | 24.1 | 23.3 | 123 NREs in pass 4 (Enemy.ManageAI, before the null guards); none in pass 5. |
| 42 | Survival 6 | 10.0 / 3.1 | ok | 161 / 215 | 0.0 | 23.8 | 2.9 | Pass 1: black squares in the rain (S1, fixed). NRE when leaving (pass 1, game quirk). |
| 43 | Survival 7 | 3.1 / 3.9 | ok | 187 / 218 | 23.7 | 24.0 | 3.7 |  |
| 44 | Survival 8 | 8.5 / 5.4 | ok | 177 / 218 | 13.7 | 24.4 | 6.6 |  |
| 45 | Survival 9 | 7.4 / 2.5 | ok | 201 / 217 | 29.5 | 24.7 | 18.3 |  |

