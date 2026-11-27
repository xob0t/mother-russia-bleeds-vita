"""Turn a PC Hosted PS Vita build from Unity 5.3.6p5 into a VPK.

The player .self becomes eboot.bin with the trial flag cleared (the community PSVita Unity
Utilities' fix, as huntdown-vita's pipeline.vita_app_files does), host-only files are left out, and
Unity's placeholder LiveArea and boot images (its logo) are replaced with the game's art from
livearea.py (ARTWORK, as huntdown-vita's VITA_ARTWORK).

    python tools/package_vpk.py <build dir> [out.vpk]
"""
import sys
import zipfile
from pathlib import Path

SKIP_DIRS = {'SymbolFiles'}
# .mrb-source.json: the build stage's record of whose build it is (tools/paths.py STAMP), not part of the app.
SKIP_FILES = {'configuration.psp2path', 'ScriptLayoutHashes.txt', '.mrb-source.json'}
SKIP_SUFFIXES = {'.self', '.bat'}
VPK_DATE = (2024, 1, 1, 0, 0, 0)
# The build's sce_sys images and the livearea.py output that replaces each.
ARTWORK = {
    'sce_sys/icon0.png': 'icon0.png',
    'sce_sys/pic0.png': 'pic0.png',
    'sce_sys/livearea/contents/bg0.png': 'bg0.png',
    'sce_sys/livearea/contents/default_gate.png': 'gate.png',
}


def artwork():
    """{name in the app: path} of the LiveArea art, made by livearea.py if out of date. Without it (no game
    data, UnityPy failing) the build's own images stay, with a warning: the VPK still installs."""
    try:
        import livearea

        folder = livearea.generate()
    except Exception as error:  # noqa: BLE001 - the art is cosmetic, packaging goes on
        print(f'warning: no LiveArea art ({error}); the VPK keeps the Unity placeholder images', file=sys.stderr)
        return {}
    return {name: folder / file for name, file in ARTWORK.items()}


def main():
    build = Path(sys.argv[1])
    vpk = Path(sys.argv[2]) if len(sys.argv) > 2 else build.with_name(build.name + '.vpk')
    selfs = list(build.glob('*.self'))
    if len(selfs) != 1:
        sys.exit(f'expected one .self in {build}, found {[p.name for p in selfs]}')
    player = bytearray(selfs[0].read_bytes())
    player[0x80] = 0  # trial flag
    marker = player.find(b'trial.png')
    if marker >= 0:
        player[marker] = 0  # no trial watermark
    art = artwork()
    with zipfile.ZipFile(vpk, 'w', zipfile.ZIP_DEFLATED) as archive:
        def add(name, data=None, path=None):
            info = zipfile.ZipInfo(name, date_time=VPK_DATE)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o100644 << 16
            archive.writestr(info, data if data is not None else path.read_bytes())

        add('eboot.bin', bytes(player))
        for path in sorted(build.rglob('*')):
            relative = path.relative_to(build)
            if path.is_dir() or relative.parts[0] in SKIP_DIRS or path.name in SKIP_FILES or path.suffix in SKIP_SUFFIXES:
                continue
            name = relative.as_posix()
            add(name, path=art.get(name, path))
    print(f'{vpk} ({vpk.stat().st_size / 2**20:.1f} MB)')


if __name__ == '__main__':
    main()
