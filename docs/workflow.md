# Workflow

Every agent works in its own git worktree and opens a pull request into `master`, as the Katana Zero port does. The orchestrator or the user merges; nobody merges their own PR.

## A worktree per task

- One worktree per task, under `C:\Users\admin\.t3\worktrees\mother-russia-bleeds-vita\`, on a branch `t3/<slug>` made from `origin/master`:

  ```
  git -C C:\Users\admin\.t3\projects\mother-russia-bleeds-vita fetch origin
  git -C C:\Users\admin\.t3\projects\mother-russia-bleeds-vita worktree add -b t3/<slug> C:\Users\admin\.t3\worktrees\mother-russia-bleeds-vita\<slug> origin/master
  ```

- The main checkout, `C:\Users\admin\.t3\projects\mother-russia-bleeds-vita`, keeps the shared state (below). Don't edit its files from a task, and leave its uncommitted changes alone.
- Commit on your branch, push it, and open the PR with `gh pr create --base master`. Commit messages end with:

  ```
  Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>
  ```

### If you still work in the main checkout

Everything works as before, except for these:

- `pipeline.py build` on its own refuses a project that a worktree assembled last, and a half-assembled one. Run the project stage first (`pipeline.py all`).
- `vita.py sync` and `install` refuse a build or VPK that a worktree made, or one that isn't finished (see below). Build your own, or pass `--any-build`.
- `shaders/check_compile.py` and `budget/budgettest.py build|audio` need a build lock: `uv run tools/lock.py run vita-build "mrb-<you>: <purpose>" --wait 3600 -- uv run tools/shaders/check_compile.py ...`.

## Shared state

A worktree has only what git tracks. The tools find the rest in the main checkout (`tools/paths.py`):

| What | Where | Why shared |
|---|---|---|
| `work/` | main checkout | the 1.2 GB export, the Unity project with its 1.9 GB Library (an hour to build from nothing), the build locks, logs, the console's records (`work/vita`), the perf runs |
| `builds/` | main checkout | the player and the VPKs |
| `tools/external/` | main checkout | AssetRipper, Mono.Cecil, the .NET SDK, vita-parse-core (gitignored, downloaded once) |

Sources always come from the checkout the tool runs from: `tools/compat`, `tools/rewriter`, `tools/unity`, `tools/shaders`, `tools/budget`, `docs`, everything git tracks. A build started in a worktree compiles that worktree's code into the shared project.

What a checkout derives from its own sources stays in its own `work/`, so a worktree never replaces the main checkout's:

- `work/managed`: the patched DLLs, from `tools/rewrite.py` (`work/managed-gog` from GOG's release).
- `work/shaders`: the translated shaders (`work/shaders-gog` from GOG's release).
- `work/bin`: MrbCompat.dll and the rewriter.
- `work/native`: MrbClock.
- `work/budget/artscale.json`: from `artscan.py`.
- The test projects: `work/shadertest`, `work/lighttest`, `work/pc-test-out`.

In the main checkout these are the same folders as before.

The main checkout is found from git's own files, without running git. A worktree's `.git` file names its git dir, and that dir's `commondir` names the repository's `.git`, whose parent is the main checkout. That is what `git rev-parse --git-common-dir` gives. When that fails, the tools stop with an error rather than fall back to the worktree, which would give it locks of its own. For example, it fails for a worktree of a `--separate-git-dir` repository, where git itself lists the git dir as the main tree. `MRB_SHARED_ROOT=<absolute path to the main checkout>` overrides it. It must hold `tools/paths.py`, and when the worktree's repository can be read, its git dir must be that repository's, so a typo can't split the locks. `uv run tools/paths.py` prints what a checkout resolves:

```
CHECKOUT    C:\Users\admin\.t3\worktrees\mother-russia-bleeds-vita\<slug>
SHARED      C:\Users\admin\.t3\projects\mother-russia-bleeds-vita
IN_WORKTREE True
WORK        C:\Users\admin\.t3\projects\mother-russia-bleeds-vita\work
...
```

In the main checkout `SHARED` is the checkout itself, and every path is the same as before worktrees.

### What keeps one tree's build out of the next

- **Code.** `work/managed` is the checkout's own and is rewritten on every project run. In a worktree, `--reuse-code` works only once that worktree has rewritten the code itself.
- **Shaders.** In a worktree, the project stage translates the worktree's `tools/shaders` into its own `work/shaders` (5-10 s) when that is missing, when its stamp (`.mrb-source.json`) hashes other sources, or when the last run was partial (shader names given). The main checkout uses its `work/shaders` as it is, the last published translation, as before. Either way, shaders whose stamp records another release of the game are translated again, and `work/shaders-gog` is made when missing.
- **Overlay.** The project's overlay (plugins, settings, editor scripts, texture and audio rules) is rewritten by `sync_tree`, which also removes what the rules no longer produce.
- **Build stage.** It builds only a project that this checkout's project stage last assembled, recorded in the project's `.mrb-inputs.json`. After another tree's project stage, run `pipeline.py all`, not `build` alone.
- **Interrupted project stage.** The project stage writes that record, marked `"complete": false`, before it changes the project, and marks it complete only at the end. A project stage that failed or was killed part way leaves a mix of two trees, so the build stage refuses it in every checkout until a project stage finishes.
- **The player and VPKs.** The build stage records whose build `builds/mrb-vita` is in `builds/mrb-vita.json`, beside the folder: Unity wipes the folder, and nothing in it reaches the app.
  - The record says `"state": "building"` from before the folder is wiped, `"failed"` when the build stops with an error, and `"built"` only at the very end. A killed build stays `building`.
  - The `built` record also holds the folder's inode. A folder rebuilt or replaced later without a record (by tools from before the records, or by hand) has a new inode, and is refused.
  - The package stage refuses a build that isn't `built`. It hashes the VPK before it takes its name, and writes the record with that sha256 beside each VPK (`<vpk>.json`, written whole, never half), then logs it.
  - `vita.py sync` and `install` refuse a build that isn't `built`, a folder whose inode isn't its record's, a VPK whose sha256 isn't its record's (repackaged since, or the packaging stopped part way), a record that can't be read (truncated, locked, bad JSON), and another checkout's build. Pass `--any-build` (also for `pipeline.py package`) to send it anyway. They only warn when the build is from this checkout but another commit.
  - A build or VPK from before the records (no `.json` beside it) is accepted, as before.
- **Texture caches.** These are shared (`work/budget-texinfo.json`, `work/budget-textures`) and keyed by the image and the plan, not by the code.
  - When you change what `sheet.texture_info` returns, raise `CACHE_VERSION` in `tools/pipeline/textures.py`. Each version has its own file (`budget-texinfo-v<N>.json`), so trees on different versions don't wipe each other's 20 minutes of facts.
  - When you change what `sheet.transform_texture` writes, raise `TRANSFORM_VERSION`.
  - The facts are seeded from the main checkout's `work/budget/artscale.json` only. A worktree's own artscan output feeds its analysis tools (`levels.py`, `dxtquality.py`), never the shared cache.
- **Reimports.** There is one Unity project. When builds alternate between trees whose sources differ, every build reimports what differs (the plugins after a code change, the shaders after a shader change, and so on). That is minutes for code, and can be much longer for texture or audio rules. Group builds from one tree when you can.

## Locks

`uv run tools/lock.py status` shows the same locks from any checkout:

- `vita-build` and `pc-build`: `work/<name>.lock` in the main checkout. Only one build runs at a time, whatever the tree. Only one editor may have the project open, and an import that's cut off can corrupt the Library.
- `vita-device`: the console, `~/.t3/vita-device-151.lock` (192.168.1.151). It's global to the machine.

## Building

Build only through the lock:

```
uv run tools/lock.py run vita-build "mrb-<slug>: <purpose>" --wait 3600 -- uv run tools/pipeline.py all
```

- Give the job a 2-hour limit. The editor-free build takes 3-4 minutes; with `--unity` a cold import takes about an hour.
- Tools that start an editor on a throwaway project of their own (`shaders/check_compile.py`, `budget/budgettest.py build|audio`) refuse to run outside a build lock, in every checkout. Run them the same way: `lock.py run vita-build ... -- uv run tools/shaders/check_compile.py ...`.
- Never kill a build mid-import. If the limit is near, let it finish. A killed editor can leave the Library corrupt for every tree.
- Queue in short steps with `lock.py wait vita-build --wait <s>`, then `run ... --wait 0`. Time spent waiting counts against your own limit.
- An unexpected `== rip` that re-exports means a bad stamp. Stop and report it instead of letting a re-export and a full reimport run.
- The package step writes `builds/mrb-vita-<date>-<time>-<sha8>.vpk` and logs which checkout and commit it came from. Install that versioned name, not `builds/mrb-vita.vpk`.
- Run `pipeline.py package` and `vita.py sync` under the `vita-build` lock, so no build replaces `builds/mrb-vita` while they read it. The runs nest: `uv run tools/lock.py run vita-build "mrb-<slug>: sync" --wait 3600 -- uv run tools/lock.py run vita-device "mrb-<slug>: sync" --wait 600 -- uv run tools/vita.py sync`.

## The console

- Touch the Vita only inside `lock.py run vita-device ...` or through `vita.py`, which takes the lock itself (docs/vita.md).
- Log each install in your PR: the time and the VPK name.
- Never install over another agent's test run. If `vita-device` is held, wait for it. When you get the lock, the build on the console may be someone else's, so install yours before you test.

## Pull requests

Into `master`, with the body in three sections:

- **Problem**: what was wrong or missing, with the evidence.
- **Change**: what the PR does.
- **Testing**: what you ran and what it showed: console log lines, screenshots, numbers, and the VPK name of each install, with its time.

End the body with the generated-with line. Don't merge your own PR.
