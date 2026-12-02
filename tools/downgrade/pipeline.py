"""Translate the installed PC build of Mother Russia Bleeds (Unity 5.3.6p5, Mono) into a Unity 2018.2 project
and a PS Vita / Windows player via vita-port-kit.

    uv run tools/downgrade/pipeline.py rip|code|link|loadcheck|project|build|package|quickcode
"""

import hashlib
import json
import os
import re
import sys
from pathlib import Path
from typing import ClassVar

import asset_rules
import common  # registers MRB's BUILD_SWITCHES in vitakit.common
from vitakit.common import TOOLS, file_hash, log, meta_of
from vitakit.downgrade.pipeline import NON_CODE_INPUTS, Pipeline, Rule, link_xml_rule

EXECUTION_ORDER = re.compile(rb'^(  executionOrder:) \{\}\r?\n', re.MULTILINE)
EXTRA_PROJECT_INPUTS = (
    'budget/rules.py',
    'budget/sheet.py',
    'shaders/*.py',
    'shaders/vita/*.cginc',
)


def release_stamp(game: Path) -> str:
    """Identity digest of the selected game release (Steam vs GOG) from its code and globalgamemanagers."""
    data = common.mrb_game_data(game)
    h = hashlib.sha256()
    for rel in ('Managed/Assembly-CSharp.dll', 'globalgamemanagers'):
        p = data / rel
        h.update(f'{rel}:{file_hash(p)}\n'.encode())
    return h.hexdigest()


def execution_orders(game: Path):
    """{assembly name without .dll: {full class name: order}} of the game's scripts with non-zero execution order."""
    import UnityPy

    data = common.mrb_game_data(game)
    env = UnityPy.load(str(data / 'globalgamemanagers'), str(data / 'globalgamemanagers.assets'))
    orders = {}
    for obj in env.objects:
        if obj.type.name != 'MonoScript':
            continue
        script = obj.read()
        if script.m_ExecutionOrder:
            name = f'{script.m_Namespace}.{script.m_ClassName}' if script.m_Namespace else script.m_ClassName
            orders.setdefault(script.m_AssemblyName.removesuffix('.dll'), {})[name] = script.m_ExecutionOrder
    return orders


def with_execution_order(meta: bytes, orders: dict, name: str):
    if not orders:
        return meta
    lines = b''.join(f'    {cls}: {order}\n'.encode() for cls, order in sorted(orders.items()))
    meta, count = EXECUTION_ORDER.subn(lambda m: m[1] + b'\n' + lines, meta, count=1)
    if not count:
        sys.exit(f'{name}.dll.meta has no empty executionOrder to give the game\'s script orders')
    return meta


_COMPAT_DIR = Path(__file__).resolve().parent / 'compat'
_KIT_REMAINDERS = {'ProbeFiles.cs', 'Saves.cs', 'Diag.cs'}
_MRB_COMPAT = sorted(f'compat/{p.name}' for p in _COMPAT_DIR.glob('*.cs') if p.name not in _KIT_REMAINDERS)


class Mrb(Pipeline):
    compat_parts: ClassVar[list[str]] = [
        'kit:Compat2018.cs',
        'kit:compat/ApiShimsUnity5.cs',
        'kit:compat/ProbeFiles.cs',
        'compat/ProbeFiles.cs',
        'kit:compat/Helpers.cs',
        'kit:compat/Diag.cs',
        'kit:compat/Phases.cs',
        'compat/Diag.cs',
        'kit:compat/Settings.cs',
        'kit:compat/Window.cs',
        'kit:compat/Saves.cs',
        'compat/Saves.cs',
        'kit:compat/Clock.cs',
        'kit:compat/PowerWatch.cs',
        'kit:compat/Trophies.cs',
        'kit:compat/Gc.cs',
        'kit:compat/RewiredPlatform.cs',
        *_MRB_COMPAT,
    ]
    compat_defines = ('VITAKIT_HEARTBEAT_PERCENTILES', 'VITAKIT_PHASES_SKIP_MOUSE')
    compat_modules: ClassVar[list[str]] = [
        'UIModule',
        'AssetBundleModule',
        'TextRenderingModule',
        'AudioModule',
        'ScreenCaptureModule',
        'ImageConversionModule',
        'JSONSerializeModule',
        'AnimationModule',
        'ParticleSystemModule',
        'PhysicsModule',
        'Physics2DModule',
    ]
    rewriter_parts: ClassVar[list[str]] = [
        'kit:DowngradeAssemblies.cs',
        'DowngradeAssemblies.cs',
        'kit:rewriter/Redirect.cs',
        'kit:rewriter/Runtime.cs',
        'kit:rewriter/Patches.cs',
        'kit:rewriter/Stack.cs',
        'rewriter/MrbHelpers.cs',
        'rewriter/Passes.cs',
        'rewriter/MenuPasses.cs',
        'rewriter/VitaMemoryPasses.cs',
        'rewriter/PerfPasses.cs',
        'rewriter/PerfGpuPasses.cs',
        'rewriter/PerfLoadPasses.cs',
        'rewriter/PerfPhysicsPasses.cs',
        'rewriter/PerfScriptPasses.cs',
        'rewriter/PerfCrowdPasses.cs',
        'rewriter/DiagPasses.cs',
    ]
    # Keep VITAKIT_OBSOLETE_AS_MISSING off: FindChild exists in 2018.2 and PerfPhysicsCrowd / MenuPasses match it.
    kit_editor_scripts: ClassVar[list[str]] = ['unity/BuildUtil.cs', 'unity/DowngradeBuild.cs']
    roots: ClassVar[list[str]] = ['Assembly-CSharp', 'Assembly-CSharp-firstpass', 'Rewired_Core']
    assembly_names: ClassVar[dict[str, str]] = {
        'MRB.Game': 'Assembly-CSharp',
        'Recovered.Firstpass': 'Assembly-CSharp-firstpass',
    }
    # Export serialized for Unity 5.3.6p5; Unity 2018.2.19f1 upgrades the project on import (as Butcher does from 5.5).
    rip_version = 'source'
    native_plugins_built: ClassVar[dict[str, list[str]]] = {'clock': []}
    project_sources = (
        'pipeline.py',
        '*_rules.py',
        'common.py',
        'game_sprites.py',
        'character_assets.py',
        'prompt_assets.py',
        'rewired_assets.py',
    )

    def non_code_inputs(self, patterns=None):
        inputs = super().non_code_inputs(patterns)
        if patterns is None or patterns == self.project_sources:
            for pattern in EXTRA_PROJECT_INPUTS:
                for path in sorted(TOOLS.glob(pattern)):
                    if path.is_file():
                        inputs['tools/' + path.relative_to(TOOLS).as_posix()] = file_hash(path)
            inputs['game:release'] = release_stamp(common.default_game())
        return inputs

    def run_stage(self, args):
        # Bind MRB_GAME to the normalized --game so livearea, non_code_inputs, and downstream helpers agree.
        args.game = common.game_player(args.game)
        os.environ['MRB_GAME'] = str(args.game)
        super().run_stage(args)

    def managed(self, game: Path) -> Path:
        return common.mrb_game_data(game) / 'Managed'

    def rip_input(self, game: Path) -> Path:
        return common.game_player(game)

    def rip_stamp(self, game: Path, version: str):
        return super().rip_stamp(common.game_player(game), version)

    def assemble(self, rip_dir: Path, project: Path, version: str, game: Path, platform: str):
        stamp_file = rip_dir / self.rip_stamp_name
        expected = self.rip_stamp(game, version)
        actual = stamp_file.read_text(encoding='utf-8').strip() if stamp_file.exists() else None
        if actual != expected:
            sys.exit(
                f'Export in {rip_dir} does not match {game} (different game release or stale export). '
                f'Run `uv run tools/downgrade/pipeline.py rip --game "{game}"` first.'
            )
        super().assemble(rip_dir, project, version, game, platform)

    def quick_code(self, version: str, game: Path, force: bool = False):
        stage_inputs = self.code_stage / NON_CODE_INPUTS
        if stage_inputs.exists():
            recorded = json.loads(stage_inputs.read_text(encoding='utf-8')).get('game:release')
            current = release_stamp(game)
            if recorded and recorded != current and not force:
                sys.exit(
                    f'Saved Vita build in {self.code_stage} was built from another game release than {game}. '
                    'Run rip, project, and build with the same --game (or quickcode --force to override).'
                )
        super().quick_code(version, game, force)

    def assembly_overlay(self, exported: Path, game: Path, version: str, platform: str):
        """Write the game's script execution orders from globalgamemanagers into the rewritten DLL .meta files."""
        overlay, excluded, assemblies = super().assembly_overlay(exported, game, version, platform)
        orders = execution_orders(game)
        relative = Path('Assets') / 'Plugins'
        compat = self.compat_path(platform)
        for dll in assemblies:
            if dll == compat:
                continue
            original = self.assembly_names.get(dll.stem, dll.stem)
            meta_path = meta_of(relative / dll.name)
            overlay[meta_path] = with_execution_order(overlay[meta_path], orders.get(original, {}), dll.stem)
        log(
            'Script execution orders: '
            + ', '.join(f'{name} {len(classes)}' for name, classes in sorted(orders.items()))
        )
        return overlay, excluded, assemblies

    def link_xml(self, assemblies, platform):
        return asset_rules.link_xml(assemblies, platform)

    def asset_rules(self):
        return [
            Rule('shader', lambda c: asset_rules.shader_overlay(c.exported, c.game, c.version)),
            Rule('settings', lambda c: asset_rules.settings_overlay(c.exported, c.platform)),
            Rule('project version', lambda c: asset_rules.project_version_overlay(c.version)),
            Rule('textures', lambda c: asset_rules.texture_overlay(c.exported, c.game), platforms=('vita',)),
            Rule(
                'sprite geometry',
                lambda c: asset_rules.sprite_geometry_overlay(c.exported, c.game),
                platforms=('windows',),
            ),
            Rule('audio', lambda c: asset_rules.audio_overlay(c.exported), platforms=('vita',)),
            Rule('wav headers', lambda c: asset_rules.wav_overlay(c.exported)),
            Rule('mixers', lambda c: asset_rules.mixer_overlay(c.exported), platforms=('vita',)),
            Rule('duplicate IDs', lambda c: asset_rules.duplicate_id_overlay(c.exported)),
            Rule('rewired', lambda c: asset_rules.rewired_overlay(c.exported, c.overlay)),
            Rule('cameras', lambda c: asset_rules.camera_clear_overlay(c.exported, c.overlay)),
            Rule('characters', lambda c: asset_rules.character_overlay(c.exported, c.overlay, c.excluded)),
            Rule('movies excluded', lambda c: asset_rules.excluded_assets(c.exported)),
            Rule('prompts', lambda c: asset_rules.prompt_overlay(c.exported, c.overlay), platforms=('vita',)),
            link_xml_rule(self.link_xml),
        ]


_SWITCHES = common.BUILD_SWITCHES

PIPELINE = Mrb()

if __name__ == '__main__':
    common.normalize_game_cli()
    PIPELINE.main()
