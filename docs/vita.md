# The real PS Vita

> **Since 2026-11-25 this port has its own PS Vita, at 192.168.1.151, with its own lock `~/.t3/vita-device-151.lock`.** `vita.py` and `lock.py` default to both and never fall back to 192.168.1.139. That first console, and the global `~/.t3/vita-device.lock`, belong to the other ports (katana).

`tools/vita.py` drives the port on the user's PS Vita, and `tools/lock.py` keeps the jobs that share that console from colliding.
Both come from the other ports (butcher-vita, t2d-no-fate-vita, rubinite-vita) and work the same way.

The console runs HENkaku or Ensō with VitaShell and vitacompanion.
vitacompanion has an FTP server on port 1337 and a command server on port 1338.
The console's vitacompanion is 1.35, an extended build with the `install`, `perf` and `screenshot` commands.
The port's title ID is `MRBV00001`.
The app lives in `ux0:app/MRBV00001`, and MrbCompat's files are in `ux0:data/MRB`: `args.txt`, `log.txt`, `log.prev.txt`, `shots/` and the saves.

## Finding the console

`vita.py` uses `MRB_VITA_HOST` when it is set.
Without it, it tries 192.168.1.139, then whatever the other ports' variables hold (`CROW_VITA_HOST`, `DRIFTER_VITA_HOST`, ...).
If nothing answers on port 1337, it scans 192.168.1.0/24 and lists every address that answers on 1337, and whether 1338 answers too.
When exactly one address answers, it uses that one for the run and says so.
It never sets a variable.

## Commands

```bash
uv run tools/vita.py status                    # lock, address, vitacompanion, running app, installed titles, dumps
uv run tools/vita.py install builds/mrb-vita.vpk
uv run tools/vita.py sync                      # upload what changed in builds/mrb-vita
uv run tools/vita.py args -mrb-rewired game    # flags for the next launches
uv run tools/vita.py launch
uv run tools/vita.py log 80                    # last 80 lines of ux0:data/MRB/log.txt
uv run tools/vita.py quit
uv run tools/vita.py pull                      # ux0:data/MRB to work/vita/pull/<time>
uv run tools/vita.py crashes --pull
```

| Command | What it does |
| --- | --- |
| `status` | Shows who holds the device lock, the console's address, vitacompanion's version and commands, `perf` (the running app, clocks, fps), whether `MRBV00001` and `MRBT00001` are installed, the size of `ux0:data/MRB` and the newest crash dump. |
| `install <vpk>` | Installs a VPK through vitacompanion's `install` command. The title comes from the VPK's `param.sfo`, and the title is quit first if it is running. A VPK over 200 MB (`--thin-mb`) is installed thin: a copy without `Media/` is streamed to the installer, then each `Media/` file is uploaded from the VPK over FTP into `ux0:app/<title>/Media`. The console never needs space for the whole 850 MB package plus its 4.6 GB of extracted files. `--full` streams the whole VPK. |
| `sync [--build dir]` | Uploads the files of `builds/mrb-vita`, packed as `package_vpk.py` packs them (the `.self` as `eboot.bin` with the trial flag cleared), that differ from what the console has. It quits the game first. |
| `launch`, `quit` | Starts the title, or quits it. Use `--title MRBT00001` for the cube test. `quit` only quits when `perf` shows the title running, because vitacompanion's only quit is `quit all`. `quit --any` quits whatever is running. |
| `args [flags...]` | Writes the flags to `ux0:data/MRB/args.txt`. With no flags it empties the file. `args --show` prints it. |
| `log [n] [--prev]` | Prints the last n lines of `log.txt` (default 40, 0 for all). `--prev` prints the run before's log. |
| `pull [--to dir]` | Copies all of `ux0:data/MRB`, including `shots/`, to `work/vita/pull/<time>`. |
| `crashes [--pull] [--name N] [--dump FILE]` | Lists the crash dumps in `ux0:data`, newest last. See [Crash dumps](#crash-dumps). |
| `shot [out.png]` | vitacompanion's system screenshot (default `work/vita/shot.png`). It answers "Error: out of memory." while a Unity game is running, even the cube test, so use it on the home screen only. To see the game, use MrbCompat's own screenshots in `ux0:data/MRB/shots` and `pull`. |
| `perf`, `do "<chain>"` | vitacompanion's `perf`, or any command chain, for example `do "press cross; wait 100ms; release cross"`. `press` also takes `left-stick`/`right-stick <x> <y>` (0-255) and `front-touch`/`rear-touch <slot> <x> <y>` (front: x 0-1919, y 0-1087), released with `release front-touch <slot>`; `help` lists the commands. |

`sync` keeps a record of what it sent in `work/vita/synced-<title>.json`: each file's CRC-32 and size, tied to the console's address.
A recorded file only counts as present while the console still lists it at the recorded size.
`install` writes the record from the VPK's zip directory, so a `sync` straight after an install sends nothing.
If another checkout or tool changed the app's files without changing their sizes, delete the record and the next `sync` sends everything.

## The lock

The console is shared by every port on this PC.
They coordinate through one lock file, `~/.t3/vita-device.lock`, which `VITA_DEVICE_LOCK` overrides.
Its first line is `<holder>: <purpose> HH:MM`.
A job adds a line `pid <pid> <start time>` for the process that holds it.
A person at the console holds it as `user: <purpose>`.

Every `vita.py` command that talks to the console takes this lock as `mrb: <command> (vita.py <pid>)` and holds it until the command ends.
If someone else holds it, `vita.py` prints who and waits up to `--lock-wait` seconds (600 by default), then stops with exit code 75.
It releases the lock on every exit, including errors, Ctrl+C and Ctrl+Break.
If the process is killed outright, the pid line marks the lock as stale, and the next taker removes it.
A lock with no pid line, such as a person's or a shell script's, is never removed by anyone but its holder.
`crashes --dump` needs no console and takes no lock.

To hold the console across several commands, run them inside one `lock.py run`; the `vita.py` commands inside use that lock:

```bash
uv run tools/lock.py run vita-device "mrb: level0 test" --wait 600 -- \
    bash -c "uv run tools/vita.py sync && uv run tools/vita.py launch && sleep 60 && uv run tools/vita.py log"
uv run tools/lock.py status
```

`lock.py` is rubinite-vita's, the newest of the ports' versions.
It reads and writes the same file in the same format as the others (butcher-vita, huntdown-vita, t2d-no-fate-vita, ...), and judges staleness by the same rule: the pid line's process is gone, or has another start time.
It publishes the lock by renaming a complete file into place, which fails when the lock exists, just as the older ports' `O_EXCL` create does.
Its takers also queue in arrival order in `~/.t3/vita-device-151.lock.queue` (the lock file's name plus `.queue`), and it never clears a `user` lock.
The build locks, `vita-build` and `pc-build`, are this repository's own, in the main checkout's `work/`, which every worktree shares (docs/workflow.md).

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
