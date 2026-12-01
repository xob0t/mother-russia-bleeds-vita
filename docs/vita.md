# The real PS Vita

> **Since 2026-11-25 this port has its own PS Vita, at 192.168.1.151, with its own lock `~/.t3/vita-device-151.lock`.** Pass `MRB_VITA_HOST=192.168.1.151` and `VITA_DEVICE_LOCK=~/.t3/vita-device-151.lock` when driving this port so it never touches 192.168.1.139 (other ports).

`tools/downgrade/vita.py`, `tools/downgrade/drive.py`, and `tools/downgrade/lock.py` are thin shims onto `vita-port-kit`.
The port's title ID is `MRBV00001`, app lives in `ux0:app/MRBV00001`, logs/args/shots live in `ux0:data/mrb` (case-insensitive FAT32 on Vita), and saves live in `ux0:data/MRB/Savegame.nekro`.

## Commands

```powershell
$env:MRB_VITA_HOST='192.168.1.151'
$env:VITA_DEVICE_LOCK="$env:USERPROFILE\.t3\vita-device-151.lock"

uv run tools/downgrade/vita.py status
uv run tools/downgrade/vita.py install builds/mrb-2018.2.19f1-vita.vpk
uv run tools/downgrade/vita.py sync
uv run tools/downgrade/vita.py args -- -mrb-heartbeat 5 -mrb-level 1-1
uv run tools/downgrade/vita.py launch
uv run tools/downgrade/vita.py log 80
uv run tools/downgrade/vita.py quit
uv run tools/downgrade/vita.py crashes --pull

# Scripted run (holds vita-device lock, syncs, runs, pulls log + shots, quits, clears args):
uv run tools/downgrade/drive.py l11 "-mrb-heartbeat 5 -mrb-level 1-1 -mrb-autoplay -mrb-shots 15 l11 20" "wait 80" --sync
```

For multi-command manual sessions, wrap them in `tools/downgrade/lock.py run vita-device`:

```powershell
uv run tools/downgrade/lock.py run vita-device "mrb: test" --wait 600 -- <command>
uv run tools/downgrade/lock.py status
```

The build locks (`vita-build`, `pc-build`) live in each checkout's `work/` folder; `vita-device` is global (`VITA_DEVICE_LOCK`).

## Working with the console

- Don't kill `vita.py` while it sends or reads a file. An FTP transfer cut off part way can hang the console's FTP server until the console reboots. The first Ctrl+C lets the current file finish and then stops. A second one cuts the transfer short, cleanly.
- Uploads go to `<name>.part` and are then renamed over the target, so an interrupted upload never leaves a short file. An interrupted `sync` or thin `install` sends the unfinished file again next time.
- `sync` and `install` refuse to write while they can't tell whether the game is running (no `perf`). Set `MRB_GAME_NOT_RUNNING=1` once you have made sure it isn't.
- `sync` and `install` refuse a build that is still running, failed or was killed, a build folder replaced since its record, a VPK whose sha256 isn't its record's, an unreadable record, and a build that another checkout made (`builds/` is shared by every worktree, docs/workflow.md). The build stage records whose build it is, and its state, in `builds/mrb-vita.json`, and the package stage writes the same record beside each VPK (`<vpk>.json`). `--any-build` sends it anyway. A build from this checkout at another commit than its HEAD only gets a warning. A build with no record, from before the records, is sent as before.
- When the display goes off on its idle timer, the system pauses the game, while FTP and the command server keep answering. `log`, `launch`, `quit`, `status` and `shot` send `nosleep on; screen on` first.
- Leave the sound on during test runs, and leave other apps and their data alone.

## Sleep and resume

On 2026-11-30 the user put the console to sleep at the main menu (build `mrb-vita-20261130-0823-f316e766`) and woke it a few minutes later: the game's picture stayed but nothing answered, the Settings app hung too, and Wi-Fi never came back, so the console had to be restarted. The log (`work/playtest/hang1`) ended at the menu with nothing after the sleep, and no crash dump was written. A second try didn't hang, and other games sleep normally on this console, so it is a race in this port.

Our only code that calls the system on a timer of its own is PerfClock's keeper (`tools/compat/PerfClock.cs`), which sets the clocks through `scePowerSet*ClockFrequency` every 2 s when they are off target, and a resume resets them. It used to make that call within 2 s of waking, while the system was still restoring its own power state; Settings (battery, power) and Wi-Fi both wait on that same power service.

What the app sees of a sleep, from the diagnostic build (`mrb-vita-20261130-1229-54a7817f`, a 76.5 s sleep at the menu, 13:17-13:18:17): no `OnApplicationPause` at all and no `focus off` before the sleep; at the wake, `focus on` and the main thread's first frame together (13:18:17), the MrbPower thread 0.2 s later, and the keeper's first scePower calls (Gets; the clocks were still 444/222, so no Set) 1.2 s after the wake. Before the fix that call could land anywhere in the first 2 s, and a Set when the system had put the clocks back. So the guard can't count on a pause before the sleep: what it has is the focus event and the wall-clock jumps after it.

On the fix build (`mrb-vita-20261130-1259-b4aeca15`, commit 87b1b44) the user woke the game three times after sleeps of 1113, 139 and 135 s, and it woke every time. At each wake `focus on`, the main thread and the MrbPower thread came back within 0.5 s, the keeper saw its own jump 1-2 s later, and its first scePower call came 6-8 s after the wake (`hold over`). At the second wake the system had put the ARM back to 333, and the keeper raised it then. But at the first wake the keeper set the clocks (`reset: 333/111/222/111 -> 444/222/222/166`) 10 ms *before* `focus on`: a suspend had frozen it part way through a check. 333/111/222/111 is the system's clocks partway through the resume. So the keeper now also notes when each check starts and makes no set once a check has taken over a second by the wall clock (`MRB_CLOCK check cut by a suspend`). That change and the ones below it that came after review are compile-checked only; they aren't in b4aeca15.

- The keeper makes no scePower call while the app is paused or unfocused, or within `-mrb-clock-settle <s>` (default 5) of a resume, a refocus or a jump of the wall clock that any of the watchers sees. A 2 s wait that took much longer by the wall clock counts as a resume.
- `-mrb-clock off`: PerfClock leaves the clocks to the system: it doesn't load MrbClock, starts no keeper and reads no `perf.txt` clock flags. PerfThreads (`-mrb-threads`) still loads MrbClock for its probes.
- The keeper's own wake test is tighter than the watchers': its 2 s wait more than 1 s late counts. Each check is stamped with the time that wait ended, before the Hold test and the `perf.txt` read (either can block across a suspend), and a set happens only while the stamp is under a second old. A suspend in the instant between that test and the system call itself can't be ruled out from C#.
- A hold whose deadline is more than the settle time ahead (the wall clock stepped back, say a time sync once Wi-Fi is back) starts again from that moment, so a step back neither ends it early nor stretches it.
- A check that throws, such as `perf.txt` unreadable while the card comes back, is skipped and logged (`MRB_CLOCK check failed`, again only when the exception type changes); the keeper goes on, and a failure across a wake starts a hold. Before, the keeper thread ended at the first exception and the clocks were never kept again.
- `tools/compat/PowerWatch.cs` logs what the app sees: `MRB_POWER pause on|off`, `focus on|off`, `thread back after <s> s` (a background thread), `main thread back after <s> s`, each with the time of day, and the keeper adds `MRB_CLOCK keeper back after <s> s`, `held` and `hold over`. A log pulled after a hang says how far the resume got. `-mrb-power-log off` silences the lines; the hold stays.
- The log thread tries a failed write again every second for up to a minute, reopening the file, rather than stopping at the first error. If it gives up, later lines are dropped instead of piling up in memory.

MRB_DIRECT reads Unity's `Input`, not `sceCtrl`, and nothing else of ours calls the system on its own thread: the reads of `lights.txt` and `perf.txt`, the GPU passes and keep-rt run on the main thread, which doesn't run while the app is suspended.

## The flags file

The PS Vita gives a player no command line, so MrbCompat reads its flags (`-mrb-...`) from `ux0:data/MRB/args.txt` as well as from the command line (`tools/compat/Platform.cs`).
`vita.py args` writes that file, joining the flags with spaces.
MrbCompat splits it at any whitespace, so a value can't contain spaces.
It reads the file once, at start, so quit the game before launching with new flags.
As `Platform.cs` stands, the file is not consumed: the flags apply to every launch until `vita.py args` with no flags empties the file.

## Crash dumps

When an app crashes, the system writes `psp2core-<time>-<id>-eboot.bin.psp2dmp` to `ux0:data`.
The name doesn't say which app crashed, so check the time in the list, and the modules that `--pull` prints.
`vita.py crashes` lists the last ten dumps.
`vita.py crashes --pull` fetches the newest (or `--name <dump>`) into `work/vita/dumps` and reads it with `tools/external/vita-parse-core`.
It prints the modules, the threads (the crashed one marked `*`), the crashed thread's registers, and its PC, LR and the return addresses on its stack.
The addresses are named with the SDK's `psp2bin` (`SCE_PSP2_SDK_DIR`, by default `C:\vitasdk\sdk`) from `builds/mrb-vita/SymbolFiles`: `il2CppAssemblies.suprx` for `LIBIL2CPP_PRX`, and the player `.self` for the main module.
Those must be the symbols of the build that crashed, so pull a dump before rebuilding.
`vita.py crashes --dump FILE` reads a dump already on the PC.
