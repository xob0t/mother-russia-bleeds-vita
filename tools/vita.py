"""Drive the real PS Vita: install, update, launch and quit the port, its flags, its log, crash dumps.
From butcher-vita's and t2d-no-fate-vita's tools/downgrade/vita.py (same author, MIT), for this port.

    uv run tools/vita.py <command> [options]

  status                the device lock, the console's address, vitacompanion, the running app, what is
                        installed (MRBV00001, MRBT00001), ux0:data/MRB and the crash dumps
  install <vpk>         install a VPK through vitacompanion's `install` (title from its param.sfo). A VPK over
                        --thin-mb MB (default 200) goes thin: the VPK without Media/ is streamed to the
                        installer, then Media/ is uploaded over FTP into ux0:app/<title>
  sync [--build dir]    upload the files of builds/mrb-vita that differ from what the console has into
                        ux0:app/MRBV00001 (quits the game first)
  launch / quit         start the game, or quit it (only when perf shows it running; --any quits whatever runs)
  args [flags...]       write ux0:data/MRB/args.txt, the flags MrbCompat reads at start; none empties it;
                        --show prints it
  log [n] [--prev]      the last n lines (default 40, 0 all) of ux0:data/MRB/log.txt (--prev: log.prev.txt)
  pull [--to dir]       copy ux0:data/MRB (log, shots/, saves) to work/vita/pull/<time>
  crashes [--pull]      list the crash dumps in ux0:data, newest last; --pull fetches the newest (--name NAME
                        another) into work/vita/dumps and prints its crashed thread symbolized against
                        builds/mrb-vita/SymbolFiles; --dump FILE reads a local dump (no console)
  shot [out.png]        vitacompanion's system screenshot (not while a Unity game runs: out of memory)
  perf                  vitacompanion's clocks, CPU load, frame rate and running app
  do "<chain>"          a vitacompanion command chain, e.g. "press cross; wait 100ms; release cross"

--title T makes launch, quit and sync act on another title (MRBT00001, the cube test).

The console is at MRB_VITA_HOST, by default 192.168.1.151: this port's own PS Vita, the second one. It never
falls back to 192.168.1.139, the first console (katana's), or scans for another.

Every command that talks to the console holds its vita-device lock (~/.t3/vita-device-151.lock, lock.py)
for as long as it runs, as "mrb: <command>": it waits up to --lock-wait seconds (default 600) while someone
else holds it, saying who, then stops with exit code 75. Inside `lock.py run vita-device ...` it uses that
run's lock. Ctrl+C finishes the file being transferred, then stops and releases the lock (an FTP transfer cut
mid-file hangs the console's FTP server until it reboots); a second Ctrl+C cuts the transfer short.
docs/vita.md has the details.
"""

import argparse
import concurrent.futures
import contextlib
import ftplib
import io
import ipaddress
import json
import os
import re
import signal
import socket
import subprocess
import sys
import threading
import time
import zipfile
import zlib
from pathlib import Path

import lock
import paths

# What a VPK leaves out of a build folder, and the LiveArea art that replaces Unity's placeholders.
from package_vpk import SKIP_DIRS, SKIP_FILES, SKIP_SUFFIXES, artwork

ROOT = Path(__file__).resolve().parents[1]
TITLE = 'MRBV00001'
DATA = 'ux0:/data/MRB'  # MrbCompat's folder: args.txt, log.txt, shots/, the saves (tools/compat/Platform.cs)
ARGS = f'{DATA}/args.txt'
BUILD = paths.BUILDS / 'mrb-vita'
# The console's state, shared by every checkout: sync records, pulls, crash dumps, screenshots, thin VPKs.
OUT = paths.WORK / 'vita'
FTP_PORT, COMMAND_PORT = 1337, 1338
DEFAULT_HOST = '192.168.1.151'  # this port's console; 192.168.1.139 is katana's
KNOWN_HOSTS = (DEFAULT_HOST,)
# The variables the other ports read for the same console, tried after the known address.
OTHER_HOST_VARIABLES = (
    'CROW_VITA_HOST', 'BUTCHER_VITA_HOST', 'HUNT_VITA_HOST', 'T2D_VITA_HOST', 'RUB_VITA_HOST', 'DRIFTER_VITA_HOST',
)
SCAN_NETWORK = '192.168.1.0/24'
HOLDER = 'mrb'  # this port's name in the device lock
LOCK_WAIT_SECONDS = 600
LOCK_POLL_SECONDS = 2  # the other ports' agents leave the lock free for some 30 s between their holds
FTP_ERRORS = (OSError, EOFError, ftplib.Error)
FTP_SECONDS = 30  # connect, and any read or write of a transfer, before it counts as stalled
PART = '.part'
BLOCK = 1 << 16
KEEP_AWAKE = 'nosleep on; screen on'
WAKE_SECONDS = 5
QUIT_SECONDS = 10
THIN_MB = 200

NOT_RUNNING = 'MRB_GAME_NOT_RUNNING'  # =1: the caller vouches no game runs (VitaShell's FTP server alone)


class Unreachable(OSError):
    """The console's FTP or command server does not answer (main prints the message)."""


def log(message):
    print(time.strftime('[%H:%M:%S] ') + str(message), flush=True)


# ---------------------------------------------------------------- the console's address

HOST = None


def answers(host, port=FTP_PORT, timeout=1.5):
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except OSError:
        return False


def scan(network=SCAN_NETWORK, port=FTP_PORT):
    """The addresses of the network with something listening on port, in order."""
    hosts = [str(h) for h in ipaddress.ip_network(network).hosts()]
    with concurrent.futures.ThreadPoolExecutor(64) as pool:
        found = list(pool.map(lambda h: h if answers(h, port, 0.8) else None, hosts))
    return [h for h in found if h]


def host():
    """The console's address: MRB_VITA_HOST, else the first known address that answers on the FTP port, else
    the one address of SCAN_NETWORK that does (several: none, with a list). Asked once per run."""
    global HOST
    if HOST:
        return HOST
    chosen = os.environ.get('MRB_VITA_HOST', '').strip() or DEFAULT_HOST
    if chosen:
        if not answers(chosen):
            raise Unreachable(f'No FTP server at MRB_VITA_HOST={chosen}:{FTP_PORT}. Start vitacompanion (or '
                              "VitaShell's FTP server, Select) on the console, or point MRB_VITA_HOST at it.")
        HOST = chosen
        return HOST
    tried = list(dict.fromkeys([*KNOWN_HOSTS, *(os.environ[v].strip() for v in OTHER_HOST_VARIABLES
                                                if os.environ.get(v, '').strip())]))
    for candidate in tried:
        if answers(candidate):
            HOST = candidate
            return HOST
    log(f'Nothing answers on port {FTP_PORT} at {", ".join(tried)}; scanning {SCAN_NETWORK}')
    found = scan()
    for address in found:
        commands = 'and' if answers(address, COMMAND_PORT, 1) else 'but not'
        print(f'  {address}: port {FTP_PORT} answers, {commands} port {COMMAND_PORT}')
    if len(found) == 1:
        HOST = found[0]
        log(f'Using {HOST}; set MRB_VITA_HOST={HOST} to skip the search')
        return HOST
    if not found:
        raise Unreachable(f'No console found: nothing on {SCAN_NETWORK} answers on port {FTP_PORT}. Is the PS Vita '
                          'on, on the network, with vitacompanion running (or VitaShell\'s FTP server)?')
    raise Unreachable(f'Several addresses answer on port {FTP_PORT}; set MRB_VITA_HOST to the console\'s')


# ---------------------------------------------------------------- the device lock


@contextlib.contextmanager
def device_lock(purpose, wait):
    """Holds the shared vita-device lock while the command talks to the console: the caller's run's (lock.ours),
    or a new one taken for this process (its pid line, so a vita.py killed outright leaves a lock the next taker
    finds stale), waited for up to wait seconds and released however the command ends."""
    if lock.ours('vita-device'):
        yield
        return
    holder = f'{HOLDER}: {purpose} (vita.py {os.getpid()})'
    lock.POLL_SECONDS = LOCK_POLL_SECONDS
    try:
        taken = lock.take('vita-device', holder, wait, process=True)
    except KeyboardInterrupt:
        lock.release('vita-device', holder)  # only if the take got as far as the file (ours, this process)
        raise
    if taken != 0:
        print(f'vita.py: the console stayed held for {wait:.0f} s by {lock.holding("vita-device")}; '
              'try again later (--lock-wait SECONDS waits longer)', file=sys.stderr)
        sys.exit(lock.NOT_TAKEN)
    log(f'vita-device lock taken as "{holder}"')
    try:
        yield
    finally:
        lock.release('vita-device', holder)
        log('vita-device lock released')


# ---------------------------------------------------------------- vitacompanion's command server


def command(chain, timeout=10):
    """Runs a vitacompanion command chain and returns its reply (the server closes the connection after it)."""
    try:
        connection = socket.create_connection((host(), COMMAND_PORT), timeout=10)
    except OSError as error:
        raise Unreachable(f"vitacompanion's command server does not answer at {host()}:{COMMAND_PORT} ({error}). "
                          'launch, quit, install, perf and shot need vitacompanion running on the console.') from error
    with connection:
        connection.sendall((chain + '\n').encode())
        connection.settimeout(timeout)
        output = b''
        with contextlib.suppress(TimeoutError):
            while chunk := connection.recv(4096):
                output += chunk
    return output.decode(errors='replace').strip()


def commands_available():
    """The command names vitacompanion's help lists (empty: it can't tell)."""
    return {line.split()[0] for line in command('help', timeout=4).splitlines() if line.strip()}


def require(name):
    names = commands_available()
    if names and name not in names:
        hint = (' Copy the VPK to the console (an FTP client on port 1337) and install it in VitaShell.'
                if name == 'install' else '')
        sys.exit(f'The vitacompanion on the console has no `{name}` command (the released one lacks install, perf '
                 f'and screenshot).{hint}')


def nudge():
    with contextlib.suppress(OSError):
        command(KEEP_AWAKE, timeout=2)


def wake():
    """KEEP_AWAKE, then up to WAKE_SECONDS for something to draw: with the display off on its idle timer the
    system pauses the game (perf: "app: none", 0 fps) while FTP and the command server stay up."""
    nudge()
    deadline = time.time() + WAKE_SECONDS
    while time.time() < deadline:
        try:
            out = command('perf', timeout=3)
        except OSError:
            return
        fps = re.search(r'fps: app=([\d.]+) shell=([\d.]+)', out)
        if not fps or float(fps.group(1)) > 0 or float(fps.group(2)) > 0:
            return


def running_app():
    """(answered, app): the app perf names as running ('none' for none); answered False when perf can't tell
    (no command server, or no perf)."""
    wake()
    try:
        out = command('perf', timeout=5)
    except OSError:
        return False, None
    found = re.search(r'^app:\s*(\S+)', out, re.MULTILINE)
    return (True, found.group(1)) if found else (False, None)


def title_running(title):
    """True or False by perf, None when it can't tell."""
    answered, app = running_app()
    return (title in app) if answered else None


def quit_all():
    return command(f'{KEEP_AWAKE}; quit all; wait 2s')


def gone(title):
    """Whether perf shows the title gone within QUIT_SECONDS: True, False (still running), None (can't tell)."""
    deadline = time.time() + QUIT_SECONDS
    while True:
        running = title_running(title)
        if running is False:
            return True
        if time.time() >= deadline:
            return None if running is None else False
        time.sleep(1)


def quit_title(title, any_app=False):
    """Quits the title only when perf shows it running (vitacompanion's only quit is `quit all`, which would end
    whatever the console shows); any_app quits whatever runs. Exit code 1 when it can't be told or didn't work."""
    if any_app:
        print(quit_all())
        return
    running = title_running(title)
    if running is None:
        sys.exit("quit: perf can't tell which app runs, so nothing was quit (quit --any quits whatever runs)")
    if not running:
        print(f'quit: {title} is not the running app; nothing was quit')
        return
    print(quit_all())
    state = gone(title)
    if not state:
        sys.exit(f'quit: sent quit all, but {title} {"still runs" if state is False else "may still run"}')
    print(f'quit: {title} has ended')


def quit_before_writing(title, what):
    """Files replaced under a running game crash it: quit it first, and write only once perf shows it gone.
    Without perf nothing can show that, and the command stops unless MRB_GAME_NOT_RUNNING=1."""
    if os.environ.get(NOT_RUNNING) == '1':
        return
    running = title_running(title)
    if running is False:
        return
    if running is None:
        sys.exit(f"{what}: perf can't tell whether {title} runs, so nothing was written; quit it, then set "
                 f'{NOT_RUNNING}=1')
    log(f'{what}: {title} is running; quitting it first')
    print(quit_all())
    if not gone(title):
        sys.exit(f'{what}: {title} may still run after quit all; nothing was written')


def launch(title):
    reply = command(f'{KEEP_AWAKE}; launch {title}', timeout=15)
    print(reply)
    return reply


# ---------------------------------------------------------------- FTP


def ftp():
    connection = ftplib.FTP()
    try:
        connection.connect(host(), FTP_PORT, timeout=FTP_SECONDS)
    except OSError as error:
        raise Unreachable(f'No FTP server at {host()}:{FTP_PORT} ({error}). Start vitacompanion, or VitaShell\'s '
                          'FTP server (Select in VitaShell).') from error
    connection.login()
    return connection


@contextlib.contextmanager
def transferring(what):
    """Holds back Ctrl+C and Ctrl+Break while a transfer runs: the console's FTP server can hang when one is cut
    off mid-way. The first lets the transfer finish, then stops (KeyboardInterrupt); a second stops it at once."""
    if threading.current_thread() is not threading.main_thread():
        yield
        return
    caught = []

    def held(number, _frame):
        caught.append(number)
        if len(caught) > 1:
            raise KeyboardInterrupt
        print(f'\nvita.py: finishing {what} first (again to cut it short)', file=sys.stderr, flush=True)

    kinds = [signal.SIGINT, *([signal.SIGBREAK] if hasattr(signal, 'SIGBREAK') else [])]
    before = {kind: signal.signal(kind, held) for kind in kinds}
    try:
        yield
    finally:
        for kind, handler in before.items():
            signal.signal(kind, handler)
    if caught:
        raise KeyboardInterrupt


def discard_part(connection, part, reply=True):
    if reply:
        with contextlib.suppress(*FTP_ERRORS):
            connection.voidresp()  # the cut transfer's reply
    with contextlib.suppress(*FTP_ERRORS):
        connection.delete(part)


def upload(connection, target, opener):
    """Sends opener()'s stream to target: into <target>.part, then renamed over target, so a stopped upload never
    leaves target cut short. Where the part can't be written or renamed, target is written in place."""
    part = target + PART
    with transferring(target):
        try:
            with opener() as stream:
                connection.storbinary(f'STOR {part}', stream, blocksize=BLOCK)
        except KeyboardInterrupt:
            discard_part(connection, part)
            raise
        except ftplib.error_perm as error:
            discard_part(connection, part, reply=False)
            log(f'{target}: {error}; writing it in place')
            with opener() as stream:
                connection.storbinary(f'STOR {target}', stream, blocksize=BLOCK)
            return
        with contextlib.suppress(ftplib.error_perm):  # not there yet
            connection.delete(target)
        try:
            connection.rename(part, target)
        except ftplib.error_perm as error:
            log(f'{target}: renaming {PART} failed ({error}); writing it in place')
            with opener() as stream:
                connection.storbinary(f'STOR {target}', stream, blocksize=BLOCK)
            discard_part(connection, part, reply=False)


def upload_bytes(connection, target, data: bytes):
    upload(connection, target, lambda: io.BytesIO(data))


def read(path):
    buffer = io.BytesIO()
    with ftp() as connection, transferring(path):
        try:
            connection.retrbinary(f'RETR {path}', buffer.write)
        except KeyboardInterrupt:
            with contextlib.suppress(*FTP_ERRORS):
                connection.voidresp()
            raise
    return buffer.getvalue()


def download(connection, remote, local: Path):
    """remote into local through local.part, so a failed transfer never leaves local short."""
    local.parent.mkdir(parents=True, exist_ok=True)
    part = local.with_name(local.name + PART)
    with part.open('wb') as handle, transferring(remote):
        connection.retrbinary(f'RETR {remote}', handle.write, blocksize=BLOCK)
    part.replace(local)


def makedirs(connection, directory, known):
    parts = directory.split('/')
    for i in range(2, len(parts) + 1):
        partial = '/'.join(parts[:i])
        if partial in known:
            continue
        with contextlib.suppress(ftplib.error_perm):  # exists
            connection.mkd(partial)
        known.add(partial)


def walk(connection, directory, prefix=''):
    """{path under directory: (size, modify)} of every file there. The console's FTP server lists a folder
    only with the trailing slash."""
    found = {}
    for name, facts in connection.mlsd(directory.rstrip('/') + '/', facts=['type', 'size', 'modify']):
        if name in ('.', '..'):
            continue
        if facts.get('type') == 'dir':
            found.update(walk(connection, f'{directory.rstrip("/")}/{name}', f'{prefix}{name}/'))
        else:
            found[prefix + name] = (int(facts.get('size', 0)), facts.get('modify', ''))
    return found


def exists(connection, directory):
    try:
        list(connection.mlsd(directory.rstrip('/') + '/'))
    except ftplib.error_perm:
        return False
    return True


# ---------------------------------------------------------------- what the console has (sync records)


def record_path(title):
    return OUT / f'synced-{title}.json'


def read_record(title):
    """{name: [crc32, size]} of the files this checkout last put into ux0:app/<title>, on this console. CRC-32,
    as the VPK's zip directory has it for every file, so an install records what it sent without reading it."""
    try:
        record = json.loads(record_path(title).read_text())
    except (OSError, ValueError):
        return {}
    return record.get('files', {}) if record.get('host') == host() else {}


def write_record(title, files):
    record_path(title).parent.mkdir(parents=True, exist_ok=True)
    part = record_path(title).with_suffix('.part')
    part.write_text(json.dumps({'host': host(), 'title': title, 'files': files}, indent=0))
    part.replace(record_path(title))


def player_eboot(build: Path):
    """The build's player .self as eboot.bin, with its trial flag and watermark cleared (package_vpk.py)."""
    selfs = list(build.glob('*.self'))
    if len(selfs) != 1:
        sys.exit(f'expected one .self in {build}, found {[p.name for p in selfs]}')
    player = bytearray(selfs[0].read_bytes())
    player[0x80] = 0
    marker = player.find(b'trial.png')
    if marker >= 0:
        player[marker] = 0
    return bytes(player)


def app_files(build: Path):
    """(name in the app, source) of the build's files as package_vpk.py packages them: source is bytes for
    eboot.bin, else the file's path (the LiveArea art from livearea.py for Unity's placeholders)."""
    yield 'eboot.bin', player_eboot(build)
    art = artwork()
    for path in sorted(build.rglob('*')):
        relative = path.relative_to(build)
        if path.is_dir() or relative.parts[0] in SKIP_DIRS or path.name in SKIP_FILES or path.suffix in SKIP_SUFFIXES:
            continue
        name = relative.as_posix()
        yield name, art.get(name, path)


HASH_CACHE = OUT / 'crc-cache.json'  # {path: [size, mtime_ns, crc32]}, so a sync reads only the files that changed


def crc_of(source, cache):
    if isinstance(source, bytes):
        return zlib.crc32(source), len(source)
    stat = source.stat()
    key = str(source)
    known = cache.get(key)
    if known and known[0] == stat.st_size and known[1] == stat.st_mtime_ns:
        return known[2], stat.st_size
    crc = 0
    with source.open('rb') as handle:
        while block := handle.read(1 << 20):
            crc = zlib.crc32(block, crc)
    cache[key] = [stat.st_size, stat.st_mtime_ns, crc]
    return crc, stat.st_size


def opener_of(source):
    return (lambda: io.BytesIO(source)) if isinstance(source, bytes) else (lambda: source.open('rb'))


def send_files(title, entries, record, what):
    """Uploads entries [(name, opener, crc32, size)] into ux0:app/<title>, each file out of the record until it is
    whole, retrying on a new connection when the FTP server stops answering."""
    app = f'ux0:/app/{title}'
    connection = ftp()
    known, total, sent, started = set(), sum(e[3] for e in entries), 0, time.time()
    try:
        for index, (name, opener, digest, size) in enumerate(entries, 1):
            record.pop(name, None)
            write_record(title, record)
            target = f'{app}/{name}'
            for attempt in range(3):
                try:
                    makedirs(connection, target.rsplit('/', 1)[0], known)
                    upload(connection, target, opener)
                    break
                except FTP_ERRORS as error:
                    if attempt == 2:
                        raise
                    log(f'{name}: {error!r}; reconnecting')
                    with contextlib.suppress(OSError):
                        connection.close()
                    time.sleep(5)
                    connection = ftp()
                    known = set()
            record[name] = [digest, size]
            write_record(title, record)
            sent += size
            rate = sent / 2**20 / max(time.time() - started, 0.001)
            log(f'{what} {index}/{len(entries)} {name} ({sent >> 20} of {total >> 20} MB, {rate:.1f} MB/s)')
    finally:
        with contextlib.suppress(*FTP_ERRORS):
            connection.quit()


def check_owner(target: Path, any_build):
    """builds/ is shared by every checkout (docs/workflow.md): between your build and your sync another tree's
    build may have started or replaced it. The record beside the build folder or VPK (paths.record_of) says whose
    build it is and whether it finished. Refused unless --any-build: what paths.check_record finds (an unreadable
    record, a build still running, failed or killed, a folder replaced since its record, a VPK whose sha256 isn't
    its record's), and a build from another checkout. One from this checkout at another commit than its HEAD now
    gets a warning. No record (a build or VPK from before the records) is sent as before."""
    record, problems = paths.check_record(target)
    for problem in problems:
        if not any_build:
            sys.exit(f'{problem}. Wait for it or build again (docs/workflow.md), '
                     'or pass --any-build to send it anyway')
        log(f'{problem}: sending it anyway (--any-build)')
    what = target.name if target.is_file() else target
    if not record or 'checkout' not in record:
        return
    built = f'{what} was built from {record["checkout"]} at {record.get("commit")} ({record.get("built", "?")})'
    if not paths.from_here(record):
        if any_build:
            log(f'{built}, not from {paths.CHECKOUT}: sending it anyway (--any-build)')
            return
        sys.exit(f'{built}, not from this checkout ({paths.CHECKOUT}): another tree built it after you, or you never '
                 'built. Build again (docs/workflow.md), or pass --any-build to send it anyway')
    now = paths.head()
    if now and record.get('commit') and now != record['commit']:
        log(f'warning: {built}; this checkout is at {now} now')


def sync(build: Path, title, any_build=False):
    if not any(build.glob('*.self')):
        sys.exit(f'No PS Vita build in {build}')
    check_owner(build, any_build)  # the build stage's record, builds/mrb-vita.json
    cache = {}
    with contextlib.suppress(OSError, ValueError):
        cache = json.loads(HASH_CACHE.read_text())
    local = []
    for name, source in app_files(build):
        digest, size = crc_of(source, cache)
        local.append((name, opener_of(source), digest, size))
    HASH_CACHE.parent.mkdir(parents=True, exist_ok=True)
    HASH_CACHE.write_text(json.dumps(cache, indent=0))
    with ftp() as connection:
        try:
            listed = walk(connection, f'ux0:/app/{title}')
        except ftplib.error_perm:
            sys.exit(f'ux0:app/{title} does not exist: install the VPK once (vita.py install builds/mrb-vita.vpk)')
    record = read_record(title)
    # A recorded file counts as there only while the console lists it at the recorded size.
    record = {n: e for n, e in record.items() if n in listed and listed[n][0] == e[1]}
    changed = [e for e in local if record.get(e[0]) != [e[2], e[3]]]
    if not changed:
        log(f'Nothing to send: ux0:app/{title} has the {len(local)} files of {build.name}')
        write_record(title, record)
        return
    log(f'{len(changed)} of {len(local)} files differ ({sum(e[3] for e in changed) >> 20} MB)')
    quit_before_writing(title, 'sync')
    send_files(title, changed, record, 'sync')
    log(f'Synced {len(changed)} files to ux0:app/{title}')


# ---------------------------------------------------------------- install


def vpk_title(vpk: Path):
    """TITLE_ID from the VPK's sce_sys/param.sfo."""
    with zipfile.ZipFile(vpk) as archive:
        sfo = archive.read('sce_sys/param.sfo')
    if sfo[:4] != b'\0PSF':
        sys.exit(f'{vpk}: sce_sys/param.sfo is not a param.sfo')
    keys, values, count = (int.from_bytes(sfo[o : o + 4], 'little') for o in (8, 12, 16))
    for i in range(count):
        entry = sfo[20 + 16 * i : 36 + 16 * i]
        key_at = keys + int.from_bytes(entry[0:2], 'little')
        key = sfo[key_at : sfo.index(b'\0', key_at)].decode()
        if key == 'TITLE_ID':
            length = int.from_bytes(entry[4:8], 'little')
            at = values + int.from_bytes(entry[12:16], 'little')
            return sfo[at : at + length].rstrip(b'\0').decode()
    sys.exit(f'{vpk}: its param.sfo has no TITLE_ID')


def thin_vpk(vpk: Path):
    """A copy of the VPK without Media/, in work/vita."""
    thin = OUT / f'{vpk.stem}-thin.vpk'
    thin.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(vpk) as source, zipfile.ZipFile(thin, 'w', zipfile.ZIP_DEFLATED) as target:
        for info in source.infolist():
            if not info.filename.startswith('Media/') and not info.is_dir():
                target.writestr(info, source.read(info))
    return thin


def stream_install(vpk: Path):
    """Streams the VPK to vitacompanion's `install - <size>`: the console extracts it as it arrives and promotes
    it; the reply starts with "Installed" when it worked."""
    size = vpk.stat().st_size
    try:
        connection = socket.create_connection((host(), COMMAND_PORT), timeout=30)
    except OSError as error:
        raise Unreachable(f"vitacompanion's command server does not answer at {host()}:{COMMAND_PORT}") from error
    with connection, vpk.open('rb') as handle, transferring(f'sending and installing {vpk.name}'):
        connection.sendall(f'install - {size}\n'.encode())
        connection.settimeout(300)  # the Vita stops reading while it writes out large files
        sent, started, shown = 0, time.time(), 0
        while chunk := handle.read(1 << 20):
            connection.sendall(chunk)
            sent += len(chunk)
            if sent - shown >= 50 << 20 or sent == size:
                shown = sent
                rate = sent / 2**20 / max(time.time() - started, 0.001)
                log(f'Sent {sent >> 20} of {size >> 20} MB ({rate:.1f} MB/s)')
        connection.settimeout(1800)  # promoting takes a while after the last byte
        reply = b''
        while not reply.endswith(b'\n') and (chunk := connection.recv(4096)):
            reply += chunk
    reply = reply.decode(errors='replace').strip()
    print(reply)
    if not reply.startswith('Installed'):
        sys.exit(f'Installation failed: {reply or "no reply"}')


def install(vpk: Path, thin_mb, full, any_build=False):
    if not vpk.is_file():
        sys.exit(f'No VPK at {vpk}')
    check_owner(vpk, any_build)  # the package stage's record beside it, with the VPK's sha256
    title = vpk_title(vpk)
    thin = not full and vpk.stat().st_size > thin_mb << 20
    how = ', installing thin (Media/ over FTP)' if thin else ''
    log(f'{vpk.name}: title {title}, {vpk.stat().st_size >> 20} MB{how}')
    require('install')
    quit_before_writing(title, 'install')
    nudge()
    record_path(title).unlink(missing_ok=True)  # whatever the console had is replaced
    with zipfile.ZipFile(vpk) as archive:
        members = [i for i in archive.infolist() if not i.is_dir()]
    stream_install(thin_vpk(vpk) if thin else vpk)
    # The record: every member's CRC-32 from the zip directory, so a sync after it sends only differences.
    record = {i.filename: [i.CRC, i.file_size] for i in members if not (thin and i.filename.startswith('Media/'))}
    write_record(title, record)
    with zipfile.ZipFile(vpk) as archive:
        media = [(i.filename, (lambda i=i: archive.open(i)), i.CRC, i.file_size)
                 for i in members if thin and i.filename.startswith('Media/')]
        if media:
            log(f'Uploading Media/: {len(media)} files, {sum(e[3] for e in media) >> 20} MB')
            send_files(title, media, record, 'install')
    log(f'Installed {title} from {vpk.name}')


# ---------------------------------------------------------------- flags, log, pull, screenshots


def set_args(flags):
    """Writes the flags into args.txt (MrbCompat splits it at whitespace); none: an empty file."""
    line = ' '.join(word for flag in flags for word in flag.split())
    with ftp() as connection:
        makedirs(connection, DATA, set())
        upload_bytes(connection, ARGS, line.encode())
    return line


def show_args():
    try:
        return read(ARGS).decode(errors='replace').strip()
    except ftplib.error_perm:
        return ''


def print_log(lines, prev):
    nudge()
    name = 'log.prev.txt' if prev else 'log.txt'
    try:
        text = read(f'{DATA}/{name}').decode('utf-8', errors='replace').splitlines()
    except ftplib.error_perm:
        sys.exit(f'No {DATA}/{name} on the console (the game has not run with MrbCompat yet?)')
    shown = text[-lines:] if lines else text
    sys.stdout.flush()
    sys.stdout.buffer.write(('\n'.join(shown) + '\n').encode('utf-8'))
    sys.stdout.flush()


def pull(to: Path | None, skip=(), keep=()):
    to = to or OUT / 'pull' / time.strftime('%Y%m%d-%H%M%S')
    with ftp() as connection:
        try:
            listed = walk(connection, DATA)
        except ftplib.error_perm:
            sys.exit(f'No {DATA} on the console')
        for name, (size, _) in sorted(listed.items()):
            if name.endswith(PART) or (any(name.startswith(prefix) for prefix in skip) and not any(part in name for part in keep)):
                continue
            download(connection, f'{DATA}/{name}', to / name)
            print(f'{size:>10}  {name}')
    log(f'Pulled {len(listed)} files into {to}')


def shot(out: Path):
    from PIL import Image

    require('screenshot')
    remote = 'ux0:data/vitacompanion_shot.bmp'
    wake()
    reply = (command(f'{KEEP_AWAKE}; screenshot {remote}', timeout=20).splitlines() or [''])[-1]
    print(reply)
    if reply.lower().startswith('error'):
        # "Error: out of memory." while a Unity game runs (seen with the 5.3 cube test, MRBT00001, 24 Nov).
        sys.exit(f'shot: vitacompanion could not take the screenshot ({reply})')
    try:
        data = read(remote)
    except ftplib.error_perm as error:
        sys.exit(f'shot: no screenshot file on the console ({error})')
    with ftp() as connection, contextlib.suppress(ftplib.error_perm):
        connection.delete(remote)
    out.parent.mkdir(parents=True, exist_ok=True)
    Image.open(io.BytesIO(data)).convert('RGB').save(out)
    log(f'saved {out}')


# ---------------------------------------------------------------- status


def status():
    print(f'vita-device lock: {lock.holding("vita-device")}')
    print(f'console: {host()} (FTP {FTP_PORT} answers; commands {COMMAND_PORT}: '
          f'{"answers" if answers(host(), COMMAND_PORT) else "no answer"})')
    try:
        names = commands_available()
        print(f'vitacompanion: {command("version", timeout=3) or "?"}; commands: {" ".join(sorted(names)) or "?"}')
        if 'perf' in names:
            wake()
            print(command('perf', timeout=5))
    except Unreachable as error:
        print(error)
    with ftp() as connection:
        for title in (TITLE, 'MRBT00001'):
            print(f'ux0:app/{title}: {"installed" if exists(connection, f"ux0:/app/{title}") else "not installed"}')
        try:
            data = walk(connection, DATA)
            print(f'{DATA}: {len(data)} files, {sum(s for s, _ in data.values()) >> 10} KB')
        except ftplib.error_perm:
            print(f'{DATA}: none')
        dumps = crash_dumps(connection)
        print(f'crash dumps in ux0:data: {len(dumps)}' + (f', newest {dumps[-1][1]} ({dumps[-1][0]})' if dumps else ''))


# ---------------------------------------------------------------- crash dumps

PSP2BIN = 'host_tools/build/bin/psp2bin.exe'  # in the PS Vita SDK (SCE_PSP2_SDK_DIR)
STACK_WORDS = 700
ADDR2LINE_BATCH = 40
ENGINE_BASE = 0x81000000  # link address of the first segment of the player and of the IL2CPP module


def crash_dumps(connection):
    """The console's crash dumps, oldest first: (modified, name, size). Their names don't say which app crashed
    (psp2core-<time>-<id>-eboot.bin.psp2dmp); --pull reads it from the dump."""
    return sorted(
        (facts.get('modify', ''), name, int(facts.get('size', 0)))
        for name, facts in connection.mlsd('ux0:/data/', facts=['modify', 'size'])
        if name.endswith('.psp2dmp')
    )


def crashes(pull_one, name, build):
    with ftp() as connection:
        dumps = crash_dumps(connection)
        for modify, dump, size in dumps[-10:]:
            print(f'{modify}  {size:>10}  {dump}')
        if not pull_one:
            return
        if not dumps:
            sys.exit('No crash dumps on the console')
        chosen = name or dumps[-1][1]
        out = OUT / 'dumps' / chosen
        download(connection, f'ux0:/data/{chosen}', out)
        log(f'saved {out}')
    symbolize(out, build)


def parse_core(dump: Path):
    parser = paths.EXTERNAL / 'vita-parse-core'
    if not (parser / 'core.py').exists():
        sys.exit(f'No vita-parse-core in {parser}')
    sys.path.insert(0, str(parser))
    import util

    def c_str(buf, off):  # the parser is Python 2 code
        end = buf.find(b'\0', off)
        return bytes(buf[off : end if end >= 0 else len(buf)]).decode('latin-1')

    util.c_str = c_str
    import core as core_module

    core_module.c_str = c_str
    return core_module.CoreParser(str(dump))


def addr2line(binary: Path, addresses):
    if not addresses:
        return {}
    sdk = os.environ.get('SCE_PSP2_SDK_DIR', r'C:\vitasdk\sdk')
    psp2bin = Path(sdk) / PSP2BIN
    if not psp2bin.exists():
        log(f'No {psp2bin}: addresses stay unresolved (set SCE_PSP2_SDK_DIR)')
        return {}
    names = {}
    for i in range(0, len(addresses), ADDR2LINE_BATCH):
        batch = ','.join(hex(a) for a in addresses[i : i + ADDR2LINE_BATCH])
        output = subprocess.run([str(psp2bin), '-i', str(binary), '--addr2line=' + batch],
                                capture_output=True, text=True, check=False).stdout
        for block in output.split('Address:')[1:]:
            found = re.search(r'Symbol:[ \t]*(.*)', block)
            names[int(block.split()[0], 16)] = found.group(1).strip() if found else '?'
    return names


def symbolize(dump: Path, build: Path):
    """The dump's modules and threads, and the crashed thread's PC, LR and the return addresses on its stack,
    named from the build's SymbolFiles: the IL2CPP module's (LIBIL2CPP_PRX) and the player's (the main module).
    The symbols must be the build that crashed; stack scanning also finds stale return addresses."""
    core = parse_core(dump)
    modules = {m.name: m for m in core.modules}
    print('modules: ' + ', '.join(modules))
    print('threads: ' + ', '.join(f'{t.name}{"*" if t.stop_reason else ""}' for t in core.threads))
    symbols = {}
    il2cpp = build / 'SymbolFiles' / 'il2CppAssemblies.suprx'
    # The 2018.2 players name the module LIBIL2CPP_PRX, the 5.3.6p5 one Il2CppAssemblies.
    for il2cpp_name in ('LIBIL2CPP_PRX', 'Il2CppAssemblies'):
        if il2cpp_name in modules and il2cpp.exists():
            symbols[il2cpp_name] = il2cpp
    players = sorted((build / 'SymbolFiles').glob('*.self'))
    engine = next((n for n in modules if n.startswith(('UnityPlayer', 'PSP2Player')) or n.endswith('.self')), None)
    engine = engine or (core.modules[0].name if core.modules else None)
    if engine and players:
        symbols[engine] = players[0]
    thread = next((t for t in core.threads if t.stop_reason), None)
    if thread is None:
        print('No thread of the dump stopped')
        return
    print(f'crashed: {thread.name}, stop reason 0x{thread.stop_reason:x}, '
          + ' '.join(f'r{i}={v:x}' for i, v in enumerate(thread.regs.gpr[:13])))

    def locate(address):
        for name, module in modules.items():
            for segment in module.segments[:1]:
                if segment.start <= address < segment.start + segment.size:
                    return name, ENGINE_BASE + address - segment.start
        return None, None

    frames = [('PC', *locate(thread.pc)), ('LR', *locate(thread.regs.gpr[14]))]
    sp = thread.regs.gpr[13]
    for k in range(STACK_WORDS):
        try:
            value = int.from_bytes(core.read_vaddr(sp + 4 * k, 4), 'little')
        except Exception:  # noqa: BLE001 - vita-parse-core raises plain Exceptions past the dump's memory
            break
        name, link = locate(value)
        if name in symbols and value & 1:  # Thumb return addresses
            frames.append((f'sp+{4 * k:x}', name, link))
    names = {}
    for name, binary in symbols.items():
        wanted = sorted({link & ~1 for _, n, link in frames if n == name and link is not None})
        for address, symbol in addr2line(binary, wanted).items():
            names[name, address] = symbol
    for where, name, link in frames:
        if name:
            print(f'{where:>8} {name[:16]:16} {names.get((name, link & ~1), "?")[:160]}')
        else:
            print(f'{where:>8} (outside every module)')


# ---------------------------------------------------------------- main

CONSOLE = ('status', 'install', 'sync', 'launch', 'quit', 'args', 'log', 'pull', 'crashes', 'shot', 'perf', 'do')


def main():
    # Ctrl+Break ends the process without unwinding; as KeyboardInterrupt the lock is released on the way out.
    if hasattr(signal, 'SIGBREAK'):
        signal.signal(signal.SIGBREAK, signal.default_int_handler)
    sys.stdout.reconfigure(errors='replace')
    # No -h: argparse would read the game's flags (-mrb-...) after args as options.
    parser = argparse.ArgumentParser(prog='vita.py', description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter, add_help=False)
    parser.add_argument('--help', action='help', help='show this help and exit')
    parser.add_argument('command', choices=CONSOLE)
    parser.add_argument('--build', type=Path, default=BUILD, help='sync, crashes: the build folder (builds/mrb-vita)')
    parser.add_argument('--title', default=TITLE, help=f'launch, quit, sync: the title ID (default {TITLE})')
    parser.add_argument('--lock-wait', type=float, default=LOCK_WAIT_SECONDS, metavar='SECONDS',
                        help=f'how long to wait for the vita-device lock (default {LOCK_WAIT_SECONDS})')
    parser.add_argument('--thin-mb', type=int, default=THIN_MB, help='install: a VPK over this goes thin')
    parser.add_argument('--full', action='store_true', help='install: stream the whole VPK however big')
    parser.add_argument('--any-build', action='store_true',
                        help='sync, install: send a build the records refuse (another checkout\'s, unfinished, '
                             'replaced, unreadable)')
    parser.add_argument('--any', action='store_true', help='quit: quit whatever app runs')
    parser.add_argument('--show', action='store_true', help='args: print args.txt, change nothing')
    parser.add_argument('--prev', action='store_true', help="log: the run before's log")
    parser.add_argument('--to', type=Path, help='pull: the folder to copy into')
    parser.add_argument('--skip', action='append', default=[], help='pull: leave out paths starting with this (shots/); repeatable')
    parser.add_argument('--keep', action='append', default=[], help='pull: with --skip, still copy paths containing this; repeatable')
    parser.add_argument('--pull', action='store_true', help='crashes: fetch the newest dump and symbolize it')
    parser.add_argument('--name', help='crashes --pull: this dump instead of the newest')
    parser.add_argument('--dump', type=Path, help='crashes: symbolize this local dump (no console)')
    args, rest = parser.parse_known_args()
    unknown = [w for w in rest if w.startswith('--')]
    if unknown:
        parser.error(f'unknown option {unknown[0]}')
    most = {'install': 1, 'log': 1, 'shot': 1, 'args': None, 'do': None}.get(args.command, 0)
    if most is not None and len(rest) > most:
        parser.error(f'{args.command} takes {most or "no"} word(s) after it: {" ".join(rest)}')
    if args.command == 'install' and not rest:
        parser.error('install needs a VPK')
    if args.command == 'crashes' and args.dump:
        symbolize(args.dump, args.build)  # no console
        return
    purpose = ' '.join([args.command, *rest])[:80]
    try:
        with device_lock(purpose, args.lock_wait):
            dispatch(args, rest)
    except Unreachable as error:
        sys.exit(str(error))
    except KeyboardInterrupt:
        sys.exit(130)


def dispatch(args, rest):
    if args.command == 'status':
        status()
    elif args.command == 'install':
        install(Path(rest[0]), args.thin_mb, args.full, args.any_build)
    elif args.command == 'sync':
        sync(args.build, args.title, args.any_build)
    elif args.command == 'launch':
        launch(args.title)
    elif args.command == 'quit':
        quit_title(args.title, args.any)
    elif args.command == 'args':
        line = show_args() if args.show else set_args(rest)
        print('args.txt: ' + (line or '(empty)'))
    elif args.command == 'log':
        print_log(int(rest[0]) if rest else 40, args.prev)
    elif args.command == 'pull':
        pull(args.to, args.skip, args.keep)
    elif args.command == 'crashes':
        crashes(args.pull, args.name, args.build)
    elif args.command == 'shot':
        shot(Path(rest[0]) if rest else OUT / 'shot.png')
    elif args.command == 'perf':
        require('perf')
        print(command('perf', timeout=5))
    elif args.command == 'do':
        print(command(' '.join(rest), timeout=30))


if __name__ == '__main__':
    main()
