"""Install what the build needs, skipping what is already there, then print the doctor's checklist.

    uv run tools/setup.py                    # the editor-free build: no Unity install, no license
    uv run tools/setup.py --unity            # also the Unity 5.3.6p5 editor and its PS Vita module (--unity builds)
    uv run tools/setup.py --vita-sdk <archive or folder>   # your own PS Vita SDK instead of the download
    uv run tools/setup.py --game <folder>    # the game is elsewhere than in a Steam library
    uv run tools/setup.py --dry-run          # say what would be done

In this order: the Python packages (uv sync); AssetRipper 2.0.0, the .NET 8 SDK and Mono.Cecil into
tools/external; Unity 5.3.6p5's files, extracted with 7-Zip from Unity's editor installer (Unity's CDN) and its PS
Vita module installer (archive.org's copy of Unity's own) into tools/external/unity-5.3.6p5, installing and running
nothing; the PS Vita SDK (found on the machine, else SDK 3.570 from archive.org into C:\\vitasdk, patched to
3.570.071), with SCE_PSP2_SDK_DIR set for your user; with --unity, the editor and its module installed into
%LOCALAPPDATA%\\Unity\\Editors\\5.3.6p5 (both installers ask for administrator rights). Downloads stay in work/installers, so a rerun
needs none. Every download is checked against a pinned hash (tools/doctor.py), and the Unity installers against Unity Technologies' Authenticode signature
before anything is extracted from them or run.
"""

from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import doctor
import paths
from pipeline import progress
from rich.text import Text

DOWNLOADS = paths.WORK / 'installers'
UNITY_FILES = paths.EXTERNAL / f'unity-{paths.UNITY_VERSION}'
ATTEMPTS = 5


def say(step, message):
    progress.console.print(Text.assemble((f'[{step}]', 'cyan'), f' {message}'))


def fetch(url, part: Path):
    import urllib.request

    request = urllib.request.Request(url, headers={'User-Agent': 'mrb-vita-setup'})
    with urllib.request.urlopen(request, timeout=60) as response, part.open('wb') as out:
        total = int(response.headers.get('Content-Length') or 0) or None
        with progress.step(f'Downloading {url.rsplit("/", 1)[-1]}', total=total, eta=True, count='MB') as step:
            while chunk := response.read(1 << 20):
                out.write(chunk)
                step.advance(len(chunk))


def download(url, destination: Path, digest):
    """url into destination, checked against its pinned hash (SHA-256; SHA-1 for a 40-digit pin, archive.org's;
    SHA-512 for a 128-digit one, Microsoft's). A file already there with that hash is kept."""
    import http.client
    import urllib.error

    try:  # TLS through Windows' certificate store: a fresh Windows fetches root certificates on first use
        import truststore

        truststore.inject_into_ssl()
    except ImportError:
        pass
    algorithm = {40: 'sha1', 128: 'sha512'}.get(len(digest or ''), 'sha256')
    if digest and destination.exists() and doctor.file_hash(destination, algorithm) == digest:
        return destination
    destination.parent.mkdir(parents=True, exist_ok=True)
    part = destination.with_name(destination.name + '.part')
    for attempt in range(1, ATTEMPTS + 1):
        try:
            fetch(url, part)
            break
        except (OSError, http.client.HTTPException) as error:
            permanent = isinstance(error, urllib.error.HTTPError) and error.code < 500 and error.code != 429
            if permanent or attempt == ATTEMPTS:
                part.unlink(missing_ok=True)
                sys.exit(f'{url}: {error}')
            time.sleep(5 * 2 ** (attempt - 1))
    actual = doctor.file_hash(part, algorithm)
    if digest and actual != digest:
        part.unlink()
        sys.exit(f'{url}: {algorithm.upper()} {actual}, expected {digest}: corrupt, or not the pinned file')
    part.replace(destination)
    return destination


def authenticode(path: Path):
    """(status, signer subject) from PowerShell's Get-AuthenticodeSignature."""
    script = (
        '$s = Get-AuthenticodeSignature -LiteralPath $env:SETUP_SIGNED_FILE; '
        'Write-Output $s.Status; Write-Output $s.SignerCertificate.Subject'
    )
    with progress.step(f'Checking the signature of {path.name}'):
        r = subprocess.run(
            ['powershell', '-NoProfile', '-Command', script],
            capture_output=True,
            text=True,
            env={**os.environ, 'SETUP_SIGNED_FILE': str(path)},
            check=False,
        )
    lines = r.stdout.strip().splitlines() + ['', '']
    return lines[0].strip(), lines[1].strip()


def verify_unity_signature(path: Path):
    status, subject = authenticode(path)
    if status != 'Valid' or 'Unity Technologies' not in subject:
        sys.exit(
            f'{path.name}: no valid Authenticode signature of Unity Technologies (status {status}, signer '
            f'{subject or "none"}); not extracted or run'
        )
    say('unity', f'{path.name}: signed by {subject.split(",")[0]}')


class Setup:
    def __init__(self, args):
        self.args = args
        self.notes = []

    def python(self):
        if self.args.dry_run:
            say('python', 'would run uv sync')
            return
        subprocess.run(['uv', 'sync'], cwd=paths.CHECKOUT, check=True)
        say('python', 'packages in sync with uv.lock')

    def assetripper(self):
        if doctor.ASSETRIPPER.exists():
            say('assetripper', f'already installed ({doctor.ASSETRIPPER.parent})')
            return
        if self.args.dry_run:
            say('assetripper', f'would download {doctor.ASSETRIPPER_ZIP[0]}')
            return
        archive = download(
            *doctor.ASSETRIPPER_ZIP[:1], DOWNLOADS / 'AssetRipper_win_x64.zip', doctor.ASSETRIPPER_ZIP[1]
        )
        with progress.step('Extracting AssetRipper'), zipfile.ZipFile(archive) as z:
            z.extractall(doctor.ASSETRIPPER.parent)
        say('assetripper', f'installed into {doctor.ASSETRIPPER.parent}')

    def dotnet(self):
        if doctor.DOTNET.exists():
            say('dotnet', f'already installed ({doctor.DOTNET.parent})')
            return
        if self.args.dry_run:
            say('dotnet', f'would download the .NET {doctor.DOTNET_VERSION} SDK')
            return
        archive = download(
            doctor.DOTNET_ZIP[0], DOWNLOADS / doctor.DOTNET_ZIP[0].rsplit('/', 1)[1], doctor.DOTNET_ZIP[1]
        )
        with progress.step('Extracting the .NET SDK'), zipfile.ZipFile(archive) as z:
            z.extractall(doctor.DOTNET.parent)
        say('dotnet', f'installed into {doctor.DOTNET.parent}')

    def cecil(self):
        if doctor.CECIL.exists():
            say('cecil', f'already installed ({doctor.CECIL})')
            return
        if self.args.dry_run:
            say('cecil', 'would download Mono.Cecil from NuGet')
            return
        with tempfile.TemporaryDirectory() as tmp:
            package = download(doctor.CECIL_NUPKG[0], Path(tmp) / 'mono.cecil.nupkg', doctor.CECIL_NUPKG[1])
            with zipfile.ZipFile(package) as z:
                data = z.read(next(n for n in z.namelist() if n.lower().endswith('net40/mono.cecil.dll')))
        doctor.CECIL.parent.mkdir(parents=True, exist_ok=True)
        doctor.CECIL.write_bytes(data)
        say('cecil', f'installed {doctor.CECIL}')

    def seven_zip(self):
        found = doctor.seven_zip()
        if found:
            return found
        local = paths.EXTERNAL / '7-zip' / '7z.exe'
        seven_zr = download(*doctor.SEVEN_ZIP['7zr'][:1], DOWNLOADS / '7zr.exe', doctor.SEVEN_ZIP['7zr'][1])
        url, digest = doctor.SEVEN_ZIP['package']
        package = download(url, DOWNLOADS / url.rsplit('/', 1)[1], digest)
        say('7-zip', f'unpacking 7-Zip into {local.parent}')
        subprocess.run([str(seven_zr), 'x', '-y', '-bso0', '-bsp0', f'-o{local.parent}', str(package)], check=True)
        return str(local)

    def unity_files(self):
        """Unity's files, extracted from its installers: nothing installed, nothing run."""
        target = UNITY_FILES / 'Editor' / 'Data'
        gaps = doctor.missing(target, doctor.UNITY_FILES_CHECKED)
        if not gaps:
            say('unity-files', f'already in place ({target})')
            return
        if self.args.dry_run:
            say(
                'unity-files',
                f'would download the {paths.UNITY_VERSION} editor and PS Vita module installers and '
                f'extract their files into {UNITY_FILES}',
            )
            return
        if doctor.free_gb(paths.EXTERNAL) < doctor.UNITY_FILES_GB:
            sys.exit(f"Unity's files need about {doctor.UNITY_FILES_GB} GB free on {paths.EXTERNAL.anchor}")
        seven = self.seven_zip()
        partial = UNITY_FILES.with_name(UNITY_FILES.name + '.part')
        if partial.exists():
            shutil.rmtree(partial)
        for module in ('editor', 'vita'):
            url, digest = doctor.INSTALLERS[module]
            installer = download(url, DOWNLOADS / url.rsplit('/', 1)[1], digest)
            verify_unity_signature(installer)
            out = partial if module == 'editor' else partial / 'vita'
            with progress.step(f'Extracting from {installer.name}'):
                # 7-Zip exits with 1 for a warning: it reads the installer's files, not its script's commands
                code = subprocess.run(
                    [seven, 'x', '-y', '-bso0', '-bsp0', f'-o{out}', str(installer), *doctor.UNITY_FILES[module]],
                    check=False,
                ).returncode
            if code not in (0, 1):
                sys.exit(f'7-Zip exited with code {code} extracting {installer.name}')
        player = partial / 'Editor' / 'Data' / 'PlaybackEngines' / 'PSP2Player'
        player.parent.mkdir(parents=True, exist_ok=True)
        shutil.move(partial / 'vita' / doctor.UNITY_FILES_VITA_FOLDER, player)
        shutil.rmtree(partial / 'vita')
        if UNITY_FILES.exists():
            shutil.rmtree(UNITY_FILES)
        partial.rename(UNITY_FILES)
        gaps = doctor.missing(target, doctor.UNITY_FILES_CHECKED)
        if gaps:
            sys.exit(f"Unity's files: {target} lacks {gaps}")
        size = sum(p.stat().st_size for p in UNITY_FILES.rglob('*') if p.is_file()) / 2**20
        say('unity-files', f'extracted into {UNITY_FILES} ({size:.0f} MB)')

    def editor(self):
        """--unity: the editor and its PS Vita module installed (both need administrator rights)."""
        unity_exe = doctor.EDITOR / 'Editor' / 'Unity.exe'
        module = doctor.EDITOR / 'Editor' / 'Data' / 'PlaybackEngines' / 'PSP2Player' / 'PSP2Player_Il2cpp.self'
        for name, done, flags in (
            ('editor', unity_exe, f'/S /D={doctor.EDITOR}'),
            ('vita', module, f'/S /D={doctor.EDITOR}'),
        ):
            if done.exists():
                say('unity', f'{name}: already installed ({done})')
                continue
            url, digest = doctor.INSTALLERS[name]
            if self.args.dry_run:
                say('unity', f'would install {url.rsplit("/", 1)[1]} into {doctor.EDITOR}')
                continue
            installer = download(url, DOWNLOADS / url.rsplit('/', 1)[1], digest)
            verify_unity_signature(installer)
            say('unity', f'installing {installer.name} (Windows asks for administrator rights)')
            with progress.step(f'Installing {installer.name}'):
                # The module's installer requires elevation in its manifest; the editor's elevates itself.
                ps = (
                    f'$p = Start-Process -FilePath "{installer}" -ArgumentList "{flags}" -Verb RunAs -Wait '
                    '-PassThru; exit $p.ExitCode'
                )
                code = subprocess.run(['powershell', '-NoProfile', '-Command', ps], check=False).returncode
            if code or not done.exists():
                sys.exit(f'{installer.name} exited with {code}; {done} is not there')

    def vita_sdk(self):
        source = self.args.vita_sdk
        if source:
            sdk = self.install_sdk(Path(source))
        else:
            sdk = next((c for c in doctor.sdk_candidates() if (c / doctor.SDK_TOOLS[0]).exists()), None)
            if sdk is None:
                sdk = self.download_sdk()
        if sdk is None:
            return
        problem, shown = doctor.sdk_status(sdk)
        if problem:
            sys.exit(f'PS Vita SDK: {problem}')
        say('vita-sdk', f'{sdk}: version {shown}')
        self.set_env('vita-sdk', 'SCE_PSP2_SDK_DIR', sdk)

    def download_sdk(self):
        url, digest = doctor.VITA_SDK_ZIP
        if self.args.dry_run:
            say(
                'vita-sdk',
                f'no PS Vita SDK found; would download {url}, extract it to {doctor.VITA_SDK_FOLDER} and '
                f'patch it to {doctor.format_sdk_version(doctor.VITA_SDK_PATCHED)}',
            )
            return None
        say('vita-sdk', 'no PS Vita SDK found; downloading SDK 3.570 (350 MB) from archive.org')
        archive = download(url, DOWNLOADS / 'PSVITA.zip', digest)
        sdk = self.install_sdk(archive)
        for patch_url, patch_digest in doctor.VITA_SDK_PATCHES:
            patch = download(patch_url, DOWNLOADS / patch_url.rsplit('/', 1)[1], patch_digest)
            say('vita-sdk', f'applying {patch.name}')
            with zipfile.ZipFile(patch) as z:
                z.extractall(sdk.parent)
        return sdk

    def install_sdk(self, source: Path):
        if not source.exists():
            sys.exit(f'--vita-sdk: {source} does not exist')
        if source.is_dir():
            sdk = doctor.find_sdk_root(source)
            if sdk is None:
                sys.exit(f'--vita-sdk: no PS Vita SDK in {source}')
            return sdk
        destination = Path(self.args.vita_sdk_dir or doctor.VITA_SDK_FOLDER)
        existing = doctor.find_sdk_root(destination) if destination.exists() else None
        if existing:
            return existing
        if self.args.dry_run:
            say('vita-sdk', f'would extract {source} to {destination}')
            return None
        destination.mkdir(parents=True, exist_ok=True)
        with progress.step(f'Extracting {source.name}'):
            if source.suffix.lower() == '.zip':
                with zipfile.ZipFile(source) as z:
                    z.extractall(destination)
            else:
                subprocess.run(
                    [self.seven_zip(), 'x', '-y', '-bso0', '-bsp0', f'-o{destination}', str(source)], check=True
                )
        sdk = doctor.find_sdk_root(destination)
        if sdk is None:
            sys.exit(f'--vita-sdk: no PS Vita SDK in {destination} after extracting')
        return sdk

    def set_env(self, step, name, value):
        value = str(value)
        current, stale = doctor.env(name)
        if current and os.path.normcase(current.rstrip('\\')) == os.path.normcase(value.rstrip('\\')):
            say(step, f'{name} already set to {current}' + (' (open a new shell to see it)' if stale else ''))
            return
        if self.args.dry_run:
            say(step, f'would set {name}={value} for your user')
            return
        import winreg

        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, 'Environment', 0, winreg.KEY_SET_VALUE) as key:
            winreg.SetValueEx(key, name, 0, winreg.REG_EXPAND_SZ, value)
        os.environ[name] = value
        say(step, f'set {name}={value} for your user (new shells see it)')

    def game(self):
        """Say which game the build reads. --game is checked and reported, never saved: it is for this run (build.py
        passes it on to the pipeline), so a later build reads the default game again."""
        if self.args.game:
            folder = Path(self.args.game)
            if not paths.game_player(folder):
                sys.exit(f'--game: no {doctor.GAME_EXE} in {folder} (nor in its windows_x64)')
            say('game', f'{paths.game_source(folder)} release at {folder} (--game, for this run only)')
            return
        found, how = paths.find_game()
        say(
            'game',
            f'{paths.game_source(found)} install at {found} ({how})' if found else f'{how}: pass --game <folder>',
        )

    def run(self):
        self.python()
        self.assetripper()
        self.dotnet()
        self.cecil()
        self.unity_files()
        if self.args.unity:
            self.editor()
        self.vita_sdk()
        self.game()
        progress.console.print()
        failed = doctor.report(doctor.checks(self.args.unity, self.args.game))
        return failed


def main():
    parser = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    parser.add_argument('--unity', action='store_true', help='also install the editor and its PS Vita module')
    parser.add_argument('--vita-sdk', help='your own PS Vita SDK: an archive or a folder')
    parser.add_argument('--vita-sdk-dir', help=r'where to extract an SDK archive (default C:\vitasdk)')
    parser.add_argument('--game', help='check this game folder instead of the default one (not saved)')
    parser.add_argument('--dry-run', action='store_true', help='say what would be done, change nothing')
    args = parser.parse_args()
    sys.exit(1 if Setup(args).run() else 0)


if __name__ == '__main__':
    main()
