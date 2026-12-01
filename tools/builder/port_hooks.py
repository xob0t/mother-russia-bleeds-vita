"""The builder's hooks for Mother Russia Bleeds (port.toml [builder] hooks)."""

import sys
from pathlib import Path

from vitakit.builder import hooks

DOWNGRADE = Path(__file__).resolve().parents[1] / 'downgrade'


def port_pipeline():
    if str(DOWNGRADE) not in sys.path:
        sys.path.insert(0, str(DOWNGRADE))
    import pipeline

    return pipeline.PIPELINE


def finish(out):
    from vitakit.downgrade.pipeline import reproducible_player_data

    reproducible_player_data(out / 'Media')
    port_pipeline().native_plugins(out)
    port_pipeline().boot_config(out)


def package(out):
    from vitakit.downgrade.pipeline import package_vita

    package_vita(out)


hooks.register('finish', finish)
hooks.register('package', package)
