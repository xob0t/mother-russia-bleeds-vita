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

## Shared state

A worktree has only what git tracks. The tools find the rest in the main checkout (`tools/paths.py`):

| What | Where | Why shared |
|---|---|---|
| `work/` | main checkout | the 1.2 GB export, the Unity project with its 1.9 GB Library (an hour to build from nothing), the build locks, logs, the console's records (`work/vita`), the perf runs |
| `builds/` | main checkout | the player and the VPKs |
| `tools/external/` | main checkout | AssetRipper, Mono.Cecil, the .NET SDK, vita-parse-core (gitignored, downloaded once) |

Sources always come from the checkout the tool runs from: `tools/compat`, `tools/rewriter`, `tools/unity`, `tools/shaders`, `tools/budget`, `docs`, everything git tracks. A build started in a worktree compiles that worktree's code into the shared project. What a tool compiles from sources for its own use stays in the worktree's own `work/`: `work/bin` (MrbCompat.dll, the rewriter), `work/native` (MrbClock), `work/shaders` from a plain `translate.py` run, `work/shadertest`, `work/pc-test-out`.

The main checkout is the parent of `git rev-parse --git-common-dir`. `MRB_SHARED_ROOT=<dir>` overrides it. `uv run tools/paths.py` prints what a checkout resolves:

```
CHECKOUT    C:\Users\admin\.t3\worktrees\mother-russia-bleeds-vita\<slug>
SHARED      C:\Users\admin\.t3\projects\mother-russia-bleeds-vita
IN_WORKTREE True
WORK        C:\Users\admin\.t3\projects\mother-russia-bleeds-vita\work
...
```

In the main checkout `SHARED` is the checkout itself, and every path is the same as before worktrees.

### What keeps one tree's build out of the next

The project stage regenerates everything it derives from sources, and the shared outputs record which checkout made them (`.mrb-source.json`, and `.mrb-inputs.json` in the project):

- `work/managed`: rewritten on every project run. `--reuse-code` refuses output that another checkout wrote.
- `work/shaders`: translated again (about 10 s) when its stamp's source hash differs from this checkout's `tools/shaders`, or when the last run was partial (shader names given).
- The project's overlay (plugins, settings, editor scripts, texture and audio rules): `sync_tree` rewrites it and removes what the rules no longer produce.
- The build stage builds only a project that this checkout's project stage last assembled. After another tree's project stage, run `pipeline.py all`, not `build` alone.
- The texture caches (`work/budget-texinfo.json`, `work/budget-textures`) are keyed by the image and the plan, not by the code. When you change what `sheet.texture_info` returns, raise `CACHE_VERSION` in `tools/pipeline/textures.py`. When you change what `sheet.transform_texture` writes, raise `TRANSFORM_VERSION`.

## Locks

`uv run tools/lock.py status` shows the same locks from any checkout:

- `vita-build` and `pc-build`: `work/<name>.lock` in the main checkout. Only one build runs at a time, whatever the tree. Only one editor may have the project open, and an import that's cut off can corrupt the Library.
- `vita-device`: the console, `~/.t3/vita-device-151.lock` (192.168.1.151). It's global to the machine.

## Building

Build only through the lock:

```
uv run tools/lock.py run vita-build "mrb-<slug>: <purpose>" --wait 3600 -- uv run tools/pipeline.py all
```

- Give the job a 2-hour limit. A cold import takes about an hour.
- Never kill a build mid-import. If the limit is near, let it finish. A killed editor can leave the Library corrupt for every tree.
- Queue in short steps with `lock.py wait vita-build --wait <s>`, then `run ... --wait 0`. Time spent waiting counts against your own limit.
- An unexpected `== rip` that re-exports means a bad stamp. Stop and report it instead of letting a re-export and a full reimport run.
- The package step writes `builds/mrb-vita-<date>-<time>-<sha8>.vpk` and logs which checkout and commit it came from. Install that versioned name, not `builds/mrb-vita.vpk`.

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
